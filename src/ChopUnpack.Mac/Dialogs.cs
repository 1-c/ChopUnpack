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

        /// <summary>Asks for an archive password. Returns null when the user cancels.</summary>
        public static async Task<string> Password(Window owner, bool wasWrong)
        {
            string result = null;

            Window w = new Window();
            w.Title = AppInfo.Title + " - password";
            w.Width = 420;
            w.SizeToContent = SizeToContent.Height;
            w.CanResize = false;
            w.WindowStartupLocation = WindowStartupLocation.CenterOwner;

            TextBlock body = new TextBlock();
            body.Text = wasWrong ? "That password did not work. Enter the archive's password:" : "This archive is password-protected. Enter the password:";
            body.TextWrapping = Avalonia.Media.TextWrapping.Wrap;

            TextBox box = new TextBox();
            box.PasswordChar = '\u2022';

            CheckBox show = new CheckBox();
            show.Content = "Show password";
            show.IsCheckedChanged += delegate { box.PasswordChar = show.IsChecked == true ? '\0' : '\u2022'; };

            Button ok = new Button();
            ok.Content = "OK";
            ok.MinWidth = 90;
            ok.IsDefault = true;
            ok.Click += delegate { if (box.Text != null && box.Text.Length > 0) result = box.Text; w.Close(); };
            Button cancel = new Button();
            cancel.Content = "Cancel";
            cancel.MinWidth = 90;
            cancel.IsCancel = true;
            cancel.Click += delegate { w.Close(); };

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.Spacing = 8;
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);

            StackPanel root = new StackPanel();
            root.Margin = new Thickness(20);
            root.Spacing = 12;
            root.Children.Add(body);
            root.Children.Add(box);
            root.Children.Add(show);
            root.Children.Add(buttons);
            w.Content = root;

            w.Opened += delegate { box.Focus(); };
            await w.ShowDialog(owner);
            return result;
        }

        public static Task<bool> Info(Window owner, string title, string text)
        {
            return Ask(owner, title, text, "OK", null);
        }
    }
}
