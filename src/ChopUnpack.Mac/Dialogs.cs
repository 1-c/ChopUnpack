// ChopUnpack for macOS - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace ChopUnpack.Mac
{
    /// <summary>Small modal message boxes (Avalonia has none built in).</summary>
    internal static class Dialogs
    {
        /// <summary>Shows a message with one button (<paramref name="no"/> == null) or two. Returns true when the main button was pressed.</summary>
        public static async Task<bool> Ask(Window owner, string title, string text, string yes, string no)
        {
            bool result = false;

            Window w = new Window();
            w.Title = title;
            w.Width = 540;
            w.SizeToContent = SizeToContent.Height;
            w.CanResize = false;
            w.WindowStartupLocation = WindowStartupLocation.CenterOwner;

            TextBlock body = new TextBlock();
            body.Text = text;
            body.TextWrapping = Avalonia.Media.TextWrapping.Wrap;

            Button yesButton = new Button();
            yesButton.Content = yes;
            yesButton.MinWidth = 90;
            yesButton.Click += delegate { result = true; w.Close(); };

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.Spacing = 8;

            if (no != null)
            {
                Button noButton = new Button();
                noButton.Content = no;
                noButton.MinWidth = 90;
                noButton.Click += delegate { result = false; w.Close(); };
                buttons.Children.Add(noButton);
            }
            buttons.Children.Add(yesButton);

            StackPanel root = new StackPanel();
            root.Margin = new Thickness(20);
            root.Spacing = 16;
            root.Children.Add(body);
            root.Children.Add(buttons);
            w.Content = root;

            await w.ShowDialog(owner);
            return result;
        }

        public static Task<bool> Info(Window owner, string title, string text)
        {
            return Ask(owner, title, text, "OK", null);
        }
    }
}
