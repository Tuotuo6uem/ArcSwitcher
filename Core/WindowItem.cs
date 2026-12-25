using System.Windows.Media;

namespace ArcSwitcher.Core;

public sealed class WindowItem
{
    public IntPtr Handle { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public bool IsMinimized { get; init; }
    public ImageSource? Icon { get; set; }
    public ImageSource? Preview { get; set; }
}
