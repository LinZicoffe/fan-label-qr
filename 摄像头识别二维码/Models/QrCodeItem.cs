using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace 摄像头识别二维码.Models;

public sealed class QrCodeItem : INotifyPropertyChanged
{
    private DateTime _lastSeen;

    public QrCodeItem(int index, string content, DateTime lastSeen)
    {
        Index = index;
        Content = content;
        _lastSeen = lastSeen;
    }

    public int Index { get; }

    public string Content { get; }

    public DateTime LastSeen
    {
        get => _lastSeen;
        set
        {
            if (_lastSeen == value)
            {
                return;
            }

            _lastSeen = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LastSeenText));
        }
    }

    public string LastSeenText => $"最近识别 {LastSeen:HH:mm:ss}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
