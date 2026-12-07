"""轮询 pic 目录离线解码二维码，也可识别指定图片的二维码和印刷文字。"""

import argparse
import json
from pathlib import Path
import sys
import time

import cv2
import numpy as np
import zxingcpp


IMAGE_SUFFIXES = {".bmp", ".jpeg", ".jpg", ".png", ".tif", ".tiff", ".webp"}
POLL_INTERVAL_SECONDS = 1


def read_image(path: Path) -> np.ndarray:
    image_bytes = path.read_bytes()
    if not image_bytes:
        raise ValueError(f"图片文件为空：{path}")

    # 从字节解码，支持 Windows 上包含中文的图片路径。
    image = cv2.imdecode(np.frombuffer(image_bytes, dtype=np.uint8), cv2.IMREAD_COLOR)
    if image is None:
        raise ValueError(f"无法解码图片：{path}")
    return image


def read_qr_codes(image, *, try_downscale=True):
    return zxingcpp.read_barcodes(
        image, formats=zxingcpp.BarcodeFormat.QRCode, try_downscale=try_downscale
    )


def find_label_regions(gray):
    height, width = gray.shape
    _, mask = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY | cv2.THRESH_OTSU)
    # 闭运算填补文字和二维码留下的小间隙，提取白色圆形铭牌的外轮廓。
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (11, 11))
    mask = cv2.morphologyEx(mask, cv2.MORPH_CLOSE, kernel)
    contours, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    for contour in contours:
        x, y, box_width, box_height = cv2.boundingRect(contour)
        size = min(box_width, box_height)
        if size < min(width, height) * 0.04 or not 0.8 <= box_width / box_height <= 1.25:
            continue

        area = cv2.contourArea(contour)
        perimeter = cv2.arcLength(contour, True)
        roundness = 4 * np.pi * area / perimeter**2
        coverage = area / (box_width * box_height)
        if roundness >= 0.76 and 0.6 <= coverage <= 0.87:
            margin = round(size * 0.06)
            yield (
                max(0, x - margin),
                max(0, y - margin),
                min(width, x + box_width + margin),
                min(height, y + box_height + margin),
            )


def read_label_qr_codes(region):
    for scale in (1, 2, 3, 4, 6):
        enlarged = cv2.resize(region, None, fx=scale, fy=scale, interpolation=cv2.INTER_CUBIC)
        border = 5 * scale
        padded = cv2.copyMakeBorder(
            enlarged, border, border, border, border, cv2.BORDER_CONSTANT, value=255
        )
        codes = read_qr_codes(padded, try_downscale=False)
        if codes:
            return codes

        binary = cv2.adaptiveThreshold(
            enlarged, 255, cv2.ADAPTIVE_THRESH_GAUSSIAN_C, cv2.THRESH_BINARY, 12 * scale + 1, 5
        )
        padded = cv2.copyMakeBorder(
            binary, border, border, border, border, cv2.BORDER_CONSTANT, value=255
        )
        codes = read_qr_codes(padded, try_downscale=False)
        if codes:
            return codes
    return []


def read_photo_qr(image):
    decoded = []
    for code in read_qr_codes(image):
        top_left = code.position.top_left
        bottom_right = code.position.bottom_right
        x = (top_left.x + bottom_right.x) / 2
        y = (top_left.y + bottom_right.y) / 2
        decoded.append((x, y, code.text))

    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    for x0, y0, x1, y1 in find_label_regions(gray):
        if any(x0 <= x < x1 and y0 <= y < y1 for x, y, _ in decoded):
            continue
        for code in read_label_qr_codes(gray[y0:y1, x0:x1]):
            decoded.append(((x0 + x1) / 2, (y0 + y1) / 2, code.text))

    return [text for _, _, text in sorted(decoded)]


def image_revision(path: Path) -> tuple[int, int]:
    info = path.stat()
    return info.st_size, info.st_mtime_ns


def scan_pic(folder: Path, *, once: bool):
    folder.mkdir(exist_ok=True)
    previous = {}
    processed = {}
    while True:
        observed = {}
        for path in sorted(folder.iterdir()):
            if path.suffix.lower() not in IMAGE_SUFFIXES or not path.is_file():
                continue
            try:
                revision = image_revision(path)
            except OSError:
                continue
            observed[path] = revision

            # 文件在两次轮询间保持稳定后再读，减少读到尚未复制完的图片。
            if not once and previous.get(path) != revision:
                continue
            if processed.get(path) == revision:
                continue

            result = {"file": path.name, "qr": []}
            try:
                result["qr"] = read_photo_qr(read_image(path))
            except (OSError, ValueError, cv2.error) as error:
                if not once and isinstance(error, PermissionError):
                    continue
                result["error"] = str(error)

            try:
                if image_revision(path) != revision:
                    continue
            except OSError:
                continue
            print(json.dumps(result, ensure_ascii=False), flush=True)
            processed[path] = revision

        if once:
            return
        previous = observed
        for path in processed.keys() - observed.keys():
            del processed[path]
        time.sleep(POLL_INTERVAL_SECONDS)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image", nargs="?", type=Path, help="单张图片路径，省略时轮询 pic")
    parser.add_argument("--once", action="store_true", help="扫描一次 pic 后退出")
    args = parser.parse_args()

    if args.image is None:
        folder = Path(__file__).resolve().with_name("pic")
        if not args.once:
            print(f"正在轮询 {folder}，按 Ctrl+C 停止。", file=sys.stderr, flush=True)
        try:
            scan_pic(folder, once=args.once)
        except KeyboardInterrupt:
            return
        return

    if args.once:
        parser.error("--once 用于扫描 pic，请省略图片路径")
    try:
        image = read_image(args.image)
    except OSError as error:
        parser.error(f"无法读取图片 {args.image}（{error.strerror}）")
    except (ValueError, cv2.error) as error:
        parser.error(str(error))

    import rapidocr

    qr_codes = read_qr_codes(image)

    # 显式指定安装包内的模型，避免 RapidOCR 默认查找并下载模型。
    models = Path(rapidocr.__file__).with_name("models")
    ocr = rapidocr.RapidOCR(
        params={
            "Global.log_level": "error",
            "Det.model_path": str(models / "ch_PP-OCRv4_det_infer.onnx"),
            "Cls.model_path": str(models / "ch_ppocr_mobile_v2.0_cls_infer.onnx"),
            "Rec.model_path": str(models / "ch_PP-OCRv4_rec_infer.onnx"),
        }
    )
    ocr_result = ocr(image)
    results = {
        "qr": [code.text for code in qr_codes],
        "ocr": list(ocr_result.txts or ()),
    }
    print(json.dumps(results, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
