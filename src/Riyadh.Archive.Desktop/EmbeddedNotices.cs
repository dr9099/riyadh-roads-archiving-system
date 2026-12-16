using System.Windows;
using System.Windows.Controls;

namespace Riyadh.Archive.Desktop;

internal static class EmbeddedNotices
{
    internal static string Text
    {
        get
        {
            using var stream = typeof(EmbeddedNotices).Assembly.GetManifestResourceStream("Riyadh.ThirdPartyNotices.txt")
                ?? throw new InvalidDataException("Missing third-party notices.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
    internal static void Show(Window owner) => new Window
    {
        Owner = owner, Title = "تراخيص المكونات", Width = 760, Height = 520,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Content = new TextBox
        {
            Text = Text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FlowDirection = FlowDirection.LeftToRight, Margin = new Thickness(18)
        }
    }.ShowDialog();
}
