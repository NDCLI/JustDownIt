using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.Views;

public partial class DownloadCompletedWindow : AppFluentWindow
{
    private const uint OpenWithExecute = 0x00000004;
    private const int Cancelled = unchecked((int)0x800704C7);

    private readonly string _filePath;
    private readonly IWindowNavigator _navigator;

    public DownloadCompletedWindow(string filename, string filePath, IWindowNavigator navigator)
    {
        _filePath = filePath;
        _navigator = navigator;

        InitializeComponent();
        FileNameText.Text = filename;
        PathText.Text = filePath;
        OpenButton.IsEnabled = OpenWithButton.IsEnabled = File.Exists(filePath);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        RunAction(() =>
        {
            if (!File.Exists(_filePath))
            {
                throw new FileNotFoundException();
            }

            _navigator.OpenFile(_filePath);
            Close();
        });
    }

    private void OnOpenWith(object sender, RoutedEventArgs e)
    {
        RunAction(() =>
        {
            if (!File.Exists(_filePath))
            {
                throw new FileNotFoundException();
            }

            var info = new OpenAsInfo { File = _filePath, Flags = OpenWithExecute };
            var result = SHOpenWithDialog(new WindowInteropHelper(this).Handle, in info);
            if (result != Cancelled)
            {
                Marshal.ThrowExceptionForHR(result);
                Close();
            }
        });
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        RunAction(() =>
        {
            if (!Directory.Exists(_filePath) && !Directory.Exists(Path.GetDirectoryName(_filePath)))
            {
                throw new DirectoryNotFoundException();
            }

            _navigator.OpenContainingFolder(_filePath);
            Close();
        });
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void RunAction(Action action)
    {
        ActionError.Visibility = Visibility.Collapsed;
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or COMException)
        {
            ActionError.Visibility = Visibility.Visible;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        public string File;
        public string? Class;
        public uint Flags;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenWithDialog(IntPtr parent, in OpenAsInfo info);
}
