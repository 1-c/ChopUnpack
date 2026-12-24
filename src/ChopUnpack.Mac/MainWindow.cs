// ChopUnpack for macOS - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ChopUnpack.Core;

namespace ChopUnpack.Mac
{
    internal sealed class MainWindow : Window
    {
        private readonly TextBox txtArchive = new TextBox();
        private readonly TextBox txtDest = new TextBox();
        private readonly TextBox txtBuffer = new TextBox();
        private readonly Button btnArchive = new Button();
        private readonly Button btnDest = new Button();
        private readonly Button btnStart = new Button();
        private readonly Button btnCancel = new Button();
        private readonly CheckBox chkCrc = new CheckBox();
        private readonly CheckBox chkDelete = new CheckBox();
        private readonly TextBlock lblStatus = new TextBlock();
        private readonly ProgressBar pbFile = new ProgressBar();
        private readonly ProgressBar pbAll = new ProgressBar();
        private readonly StackPanel logPanel = new StackPanel();
        private readonly ScrollViewer logScroll = new ScrollViewer();
        private readonly DispatcherTimer timer = new DispatcherTimer();

        // Written by the worker thread, read by the UI timer.
        private readonly object sync = new object();
        private int curIndex, curTotal;
        private string curName = "";
        private long fileDone, fileSize, allDone, allTotal;
        private readonly Queue<KeyValuePair<LogLevel, string>> logQueue = new Queue<KeyValuePair<LogLevel, string>>();

        private CancellationTokenSource cts;
        private bool running;
        private bool closeRequested;
        private bool closeConfirmed;

        public MainWindow(string[] args)
        {
            Title = "ChopUnpack v" + AppInfo.Version;
            Width = 800;
            Height = 660;
            MinWidth = 680;
            MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Content = BuildLayout();
            WireEvents();

            if (args != null && args.Length >= 1 && File.Exists(args[0])) txtArchive.Text = args[0];
            if (args != null && args.Length >= 2) txtDest.Text = args[1];
            SuggestDestination();

            AppendLog(LogLevel.Info, "Choose an archive and a destination folder, then press Start.");
            AppendLog(LogLevel.Info, "Files are extracted from the END of the archive and cut off it one by one, so you only need free space for the largest file.");
        }

        // ------------------------------------------------------------------ layout

        private Control BuildLayout()
        {
            // paths
            Grid paths = new Grid();
            paths.ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto");
            paths.RowDefinitions = new RowDefinitions("Auto,Auto");
            paths.ColumnSpacing = 8;
            paths.RowSpacing = 8;
            AddPathRow(paths, 0, "Archive:", txtArchive, btnArchive);
            AddPathRow(paths, 1, "Extract to:", txtDest, btnDest);

            // options
            txtBuffer.Text = "5";
            txtBuffer.Width = 70;
            ToolTip.SetTip(txtBuffer, "A safety cushion: extraction stops instead of filling the drive below this amount.");

            TextBlock bufferLabel = new TextBlock();
            bufferLabel.Text = "Keep at least this much free space (GB):";
            bufferLabel.VerticalAlignment = VerticalAlignment.Center;

            StackPanel bufferRow = new StackPanel();
            bufferRow.Orientation = Orientation.Horizontal;
            bufferRow.Spacing = 8;
            bufferRow.Children.Add(bufferLabel);
            bufferRow.Children.Add(txtBuffer);

            chkCrc.Content = "Verify the CRC-32 of every file before cutting it off the archive (recommended)";
            chkCrc.IsChecked = true;
            chkDelete.Content = "Delete the archive when everything has been extracted";
            chkDelete.IsChecked = true;

            TextBlock optionsHeader = new TextBlock();
            optionsHeader.Text = "Options";
            optionsHeader.FontWeight = FontWeight.SemiBold;

            StackPanel options = new StackPanel();
            options.Spacing = 6;
            options.Children.Add(optionsHeader);
            options.Children.Add(bufferRow);
            options.Children.Add(chkCrc);
            options.Children.Add(chkDelete);

            // buttons
            btnStart.Content = "Start";
            btnStart.MinWidth = 100;
            btnCancel.Content = "Cancel";
            btnCancel.MinWidth = 100;
            btnCancel.IsEnabled = false;
            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.Spacing = 8;
            buttons.Children.Add(btnStart);
            buttons.Children.Add(btnCancel);

            // progress
            lblStatus.Text = "Ready.";
            lblStatus.TextTrimming = TextTrimming.CharacterEllipsis;
            foreach (ProgressBar pb in new ProgressBar[] { pbFile, pbAll })
            {
                pb.Minimum = 0;
                pb.Maximum = 1000;
                pb.Value = 0;
                pb.Height = 16;
            }
            TextBlock lblFile = new TextBlock();
            lblFile.Text = "This file";
            lblFile.VerticalAlignment = VerticalAlignment.Center;
            TextBlock lblAll = new TextBlock();
            lblAll.Text = "Overall";
            lblAll.VerticalAlignment = VerticalAlignment.Center;

            Grid progress = new Grid();
            progress.ColumnDefinitions = new ColumnDefinitions("Auto,*");
            progress.RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
            progress.ColumnSpacing = 8;
            progress.RowSpacing = 6;
            Grid.SetRow(lblStatus, 0);
            Grid.SetColumn(lblStatus, 0);
            Grid.SetColumnSpan(lblStatus, 2);
            Grid.SetRow(lblFile, 1);
            Grid.SetColumn(lblFile, 0);
            Grid.SetRow(pbFile, 1);
            Grid.SetColumn(pbFile, 1);
            Grid.SetRow(lblAll, 2);
            Grid.SetColumn(lblAll, 0);
            Grid.SetRow(pbAll, 2);
            Grid.SetColumn(pbAll, 1);
            progress.Children.Add(lblStatus);
            progress.Children.Add(lblFile);
            progress.Children.Add(pbFile);
            progress.Children.Add(lblAll);
            progress.Children.Add(pbAll);

            // log
            logScroll.Content = logPanel;
            logScroll.HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
            logScroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
            Border logBorder = new Border();
            logBorder.BorderThickness = new Thickness(1);
            logBorder.BorderBrush = Brushes.Gray;
            logBorder.CornerRadius = new CornerRadius(4);
            logBorder.Padding = new Thickness(6);
            logBorder.Child = logScroll;

            // footer
            TextBlock footer = new TextBlock();
            footer.Text = "ChopUnpack v" + AppInfo.Version + "  -  " + AppInfo.Copyright + "  -  MIT License  -  " + AppInfo.Url;
            footer.FontSize = 11;
            footer.Foreground = Brushes.CornflowerBlue;
            footer.TextDecorations = TextDecorations.Underline;
            footer.Cursor = new Cursor(StandardCursorType.Hand);
            ToolTip.SetTip(footer, "Open https://" + AppInfo.Url + " in your browser");
            footer.PointerPressed += delegate { OpenInBrowser("https://" + AppInfo.Url); };

            Grid root = new Grid();
            root.Margin = new Thickness(16);
            root.RowSpacing = 14;
            root.RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto");
            Control[] rows = new Control[] { paths, options, buttons, progress, logBorder, footer };
            for (int i = 0; i < rows.Length; i++)
            {
                Grid.SetRow(rows[i], i);
                root.Children.Add(rows[i]);
            }
            return root;
        }

        private static void OpenInBrowser(string url)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("/usr/bin/open");
                psi.ArgumentList.Add(url);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process.Start(psi)) { }
            }
            catch (Exception) { }
        }

        private static void AddPathRow(Grid grid, int row, string label, TextBox box, Button browse)
        {
            TextBlock l = new TextBlock();
            l.Text = label;
            l.VerticalAlignment = VerticalAlignment.Center;
            box.HorizontalAlignment = HorizontalAlignment.Stretch;
            browse.Content = "Browse...";

            Grid.SetRow(l, row);
            Grid.SetColumn(l, 0);
            Grid.SetRow(box, row);
            Grid.SetColumn(box, 1);
            Grid.SetRow(browse, row);
            Grid.SetColumn(browse, 2);
            grid.Children.Add(l);
            grid.Children.Add(box);
            grid.Children.Add(browse);
        }

        private void WireEvents()
        {
            btnArchive.Click += async delegate { await BrowseArchive(); };
            btnDest.Click += async delegate { await BrowseDestination(); };
            btnStart.Click += async delegate { await StartAsync(); };
            btnCancel.Click += delegate { RequestCancel(); };

            timer.Interval = TimeSpan.FromMilliseconds(100);
            timer.Tick += delegate { RefreshUi(); };

            Closing += OnClosing;

            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, OnDragOver);
            AddHandler(DragDrop.DropEvent, OnDrop);
        }

        // ------------------------------------------------------------------ inputs

        private async Task BrowseArchive()
        {
            FilePickerOpenOptions opts = new FilePickerOpenOptions();
            opts.Title = "Choose the archive";
            opts.AllowMultiple = false;
            FilePickerFileType archives = new FilePickerFileType("Supported archives");
            archives.Patterns = new string[] { "*.zip", "*.rar", "*.tar", "*.iso" };
            opts.FileTypeFilter = new FilePickerFileType[] { archives, FilePickerFileTypes.All };

            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(opts);
            if (files.Count == 0) return;
            string path = files[0].TryGetLocalPath();
            if (string.IsNullOrEmpty(path)) return;
            txtArchive.Text = path;
            SuggestDestination();
        }

        private async Task BrowseDestination()
        {
            FolderPickerOpenOptions opts = new FolderPickerOpenOptions();
            opts.Title = "Choose the folder to extract into";
            opts.AllowMultiple = false;

            IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(opts);
            if (folders.Count == 0) return;
            string path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(path)) txtDest.Text = path;
        }

        private void SuggestDestination()
        {
            if ((txtDest.Text ?? "").Trim().Length != 0) return;
            string a = (txtArchive.Text ?? "").Trim().Trim('"');
            if (a.Length == 0 || !File.Exists(a)) return;
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(a));
                if (!string.IsNullOrEmpty(dir)) txtDest.Text = Path.Combine(dir, Path.GetFileNameWithoutExtension(a));
            }
            catch (Exception) { }
        }

        private void OnDragOver(object sender, DragEventArgs e)
        {
            bool ok = !running && e.Data.Contains(DataFormats.Files);
            e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            if (running) return;
            IEnumerable<IStorageItem> items = e.Data.GetFiles();
            if (items == null) return;
            foreach (IStorageItem item in items)
            {
                string path = item.TryGetLocalPath();
                if (string.IsNullOrEmpty(path)) continue;
                if (Directory.Exists(path))
                {
                    txtDest.Text = path;
                }
                else if (File.Exists(path))
                {
                    txtArchive.Text = path;
                    SuggestDestination();
                }
                break;
            }
        }

        // ------------------------------------------------------------------ running

        private static bool TryParseGb(string text, out double gb)
        {
            string t = (text ?? "").Trim().Replace(',', '.');
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out gb) && gb >= 0 && gb <= 100000;
        }

        private async Task StartAsync()
        {
            if (running) return;

            string archive = (txtArchive.Text ?? "").Trim().Trim('"');
            string dest = (txtDest.Text ?? "").Trim().Trim('"');
            if (archive.Length == 0 || !File.Exists(archive))
            {
                await Dialogs.Info(this, "ChopUnpack", "Please choose an existing archive file.");
                return;
            }
            if (dest.Length == 0)
            {
                await Dialogs.Info(this, "ChopUnpack", "Please choose the folder to extract into.");
                return;
            }
            try { Path.GetFullPath(dest); }
            catch (Exception)
            {
                await Dialogs.Info(this, "ChopUnpack", "The destination folder is not a valid path.");
                return;
            }
            double bufferGb;
            if (!TryParseGb(txtBuffer.Text, out bufferGb))
            {
                await Dialogs.Info(this, "ChopUnpack", "The free-space cushion must be a number of gigabytes, for example 5.");
                return;
            }

            int snapshots = await Task.Run(() => TimeMachine.CountLocalSnapshots(archive));

            string warning =
                "ChopUnpack extracts files from the END of the archive and permanently cuts each one off the archive as soon as it has been extracted and verified.\n\n"
                + "The archive file will be destroyed by this process and cannot be restored.\n\n"
                + "If you stop part-way, the files already extracted stay in the destination folder and the remaining ones stay in the (shortened) archive; "
                + "start again with the same archive to continue.\n\n"
                + "Files with the same names in the destination folder will be overwritten.";
            if (snapshots > 0)
                warning += "\n\nNote: this Mac has " + snapshots + " Time Machine local snapshot(s) on this drive. Snapshots keep the old archive data, "
                    + "so cutting the archive may NOT free space until they are removed. You can list them with \"tmutil listlocalsnapshots /\" in Terminal.";
            warning += "\n\nContinue?";

            if (!await Dialogs.Ask(this, "ChopUnpack - archive will be consumed", warning, "Start", "Cancel")) return;

            ExtractOptions options = new ExtractOptions();
            options.Archive = archive;
            options.Dest = dest;
            options.BufferBytes = (long)(bufferGb * 1073741824.0);
            options.VerifyCrc = chkCrc.IsChecked == true;
            options.DeleteArchiveWhenDone = chkDelete.IsChecked == true;

            ResetProgress();
            logPanel.Children.Clear();
            SetRunning(true);

            Extractor extractor = new Extractor();
            extractor.Log += delegate (LogLevel level, string message)
            {
                lock (sync)
                {
                    if (logQueue.Count > 20000 && level == LogLevel.Info) return;
                    logQueue.Enqueue(new KeyValuePair<LogLevel, string>(level, message));
                }
            };
            extractor.FileStarted += delegate (int index, int total, string name, long size)
            {
                lock (sync) { curIndex = index; curTotal = total; curName = name; fileSize = size; fileDone = 0; }
            };
            extractor.FileProgress += delegate (long done, long size)
            {
                lock (sync) { fileDone = done; fileSize = size; }
            };
            extractor.OverallProgress += delegate (long done, long total)
            {
                lock (sync) { allDone = done; allTotal = total; }
            };

            cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;
            ExtractionResult result;
            try
            {
                while (true)
                {
                    result = await Task.Run(() => extractor.Run(options, token));
                    if ((result.NeedsPassword || result.WrongPassword) && !closeRequested)
                    {
                        string entered = await Dialogs.Password(this, result.WrongPassword);
                        if (entered != null)
                        {
                            options.Password = entered;
                            continue;
                        }
                    }
                    break;
                }
            }
            catch (Exception ex)
            {
                result = new ExtractionResult();
                result.Outcome = ExtractOutcome.Stopped;
                result.Message = ex.Message;
            }

            timer.Stop();
            RefreshUi();
            while (DrainLog(5000)) { }
            SetRunning(false);
            cts.Dispose();
            cts = null;

            await ShowResult(result);
            if (closeRequested)
            {
                closeConfirmed = true;
                Close();
            }
        }

        private async Task ShowResult(ExtractionResult r)
        {
            string text;
            switch (r.Outcome)
            {
                case ExtractOutcome.Completed:
                    lblStatus.Text = "Done. " + r.Message;
                    pbAll.Value = pbAll.Maximum;
                    text = r.Message;
                    break;
                case ExtractOutcome.NothingToDo:
                    lblStatus.Text = r.Message;
                    text = r.Message;
                    break;
                case ExtractOutcome.Cancelled:
                    lblStatus.Text = "Stopped.";
                    text = r.Message;
                    break;
                default:
                    lblStatus.Text = "Stopped: " + r.Message;
                    text = r.Message + (r.Extracted > 0
                        ? "\n\n" + r.Extracted + " of " + r.Total + " files were extracted. Fix the problem and start again with the same archive to continue."
                        : "");
                    break;
            }
            if (!closeRequested) await Dialogs.Info(this, "ChopUnpack", text);
        }

        private void RequestCancel()
        {
            CancellationTokenSource c = cts;
            if (running && c != null)
            {
                btnCancel.IsEnabled = false;
                lblStatus.Text = "Stopping after the current block...";
                c.Cancel();
            }
        }

        private void SetRunning(bool value)
        {
            running = value;
            txtArchive.IsEnabled = !value;
            txtDest.IsEnabled = !value;
            txtBuffer.IsEnabled = !value;
            btnArchive.IsEnabled = !value;
            btnDest.IsEnabled = !value;
            chkCrc.IsEnabled = !value;
            chkDelete.IsEnabled = !value;
            btnStart.IsEnabled = !value;
            btnCancel.IsEnabled = value;
            if (value) timer.Start();
        }

        private async void OnClosing(object sender, WindowClosingEventArgs e)
        {
            if (!running || closeConfirmed) return;
            e.Cancel = true;
            bool stop = await Dialogs.Ask(this, "ChopUnpack",
                "Extraction is still running. Stop it and quit?\n\nFiles already extracted stay in the destination folder; the rest stays in the shortened archive so you can continue later.",
                "Stop and quit", "Keep running");
            if (stop)
            {
                closeRequested = true;
                RequestCancel();
            }
        }

        // ------------------------------------------------------------------ progress / log display

        private void ResetProgress()
        {
            lock (sync)
            {
                curIndex = 0;
                curTotal = 0;
                curName = "";
                fileDone = fileSize = allDone = allTotal = 0;
                logQueue.Clear();
            }
            pbFile.Value = 0;
            pbAll.Value = 0;
            lblStatus.Text = "Scanning archive...";
        }

        private void RefreshUi()
        {
            int idx, total;
            string name;
            long fd, fsz, ad, at;
            lock (sync)
            {
                idx = curIndex; total = curTotal; name = curName;
                fd = fileDone; fsz = fileSize; ad = allDone; at = allTotal;
            }

            pbFile.Value = fsz > 0 ? Math.Min(1000L, fd * 1000L / fsz) : (idx > 0 ? 1000 : 0);
            pbAll.Value = at > 0 ? Math.Min(1000L, (ad + (fsz > 0 && fd < fsz ? fd : 0)) * 1000L / at) : 0;
            if (idx > 0)
                lblStatus.Text = "File " + idx + " of " + total + ": " + name + "  (" + Fmt.Bytes(fd) + " / " + Fmt.Bytes(fsz) + ")";

            DrainLog(500);
        }

        /// <summary>Moves up to <paramref name="max"/> queued lines into the log. Returns true if more are waiting.</summary>
        private bool DrainLog(int max)
        {
            List<KeyValuePair<LogLevel, string>> batch = new List<KeyValuePair<LogLevel, string>>();
            bool more;
            lock (sync)
            {
                while (logQueue.Count > 0 && batch.Count < max) batch.Add(logQueue.Dequeue());
                more = logQueue.Count > 0;
            }
            if (batch.Count == 0) return false;
            foreach (KeyValuePair<LogLevel, string> line in batch) AppendLog(line.Key, line.Value);
            Dispatcher.UIThread.Post(delegate { logScroll.ScrollToEnd(); }, DispatcherPriority.Background);
            return more;
        }

        private void AppendLog(LogLevel level, string text)
        {
            TextBlock line = new TextBlock();
            line.Text = text;
            line.FontFamily = new FontFamily("Menlo, Monaco, Consolas, monospace");
            line.FontSize = 12;
            line.TextWrapping = TextWrapping.NoWrap;
            switch (level)
            {
                case LogLevel.Error: line.Foreground = Brushes.Firebrick; break;
                case LogLevel.Warning: line.Foreground = Brushes.DarkGoldenrod; break;
                case LogLevel.Success: line.Foreground = Brushes.SeaGreen; break;
            }
            logPanel.Children.Add(line);
            while (logPanel.Children.Count > 3000) logPanel.Children.RemoveAt(0);
        }
    }
}
