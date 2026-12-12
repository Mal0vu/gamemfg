using System.IO;
using System.Windows;

namespace InterpolatIt.App;

/// <summary>What this is, whose work it contains, and under which licenses.</summary>
public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = "Version " + (typeof(AboutWindow).Assembly.GetName().Version?.ToString(3) ?? "unknown");
        string path = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
        try { NoticesText.Text = File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            NoticesText.Text = "The license file could not be read: " + path;
        }
    }
}
