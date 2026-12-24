// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ChopUnpack.Core;

namespace ChopUnpack
{
    internal sealed class MainForm : Form
    {
        private readonly TextBox txtArchive = new TextBox();
        private readonly TextBox txtDest = new TextBox();
        private readonly Button btnArchive = new Button();
        private readonly Button btnDest = new Button();
        private readonly NumericUpDown numBuffer = new NumericUpDown();
        private readonly CheckBox chkCrc = new CheckBox();
        private readonly CheckBox chkDelete = new CheckBox();
        private readonly Button btnStart = new Button();
        private readonly Button btnCancel = new Button();
        private readonly Label lblStatus = new Label();
        private readonly Label lblFile = new Label();
        private readonly Label lblAll = new Label();
        private readonly ProgressBar pbFile = new ProgressBar();
        private readonly ProgressBar pbAll = new ProgressBar();
        private readonly RichTextBox txtLog = new RichTextBox();
        private readonly LinkLabel lnkAbout = new LinkLabel();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly ToolTip tips = new ToolTip();

        // State written by the worker thread, read by the UI timer.
        private readonly object sync = new object();
        private int curIndex, curTotal;
        private string curName = "";
        private long fileDone, fileSize, allDone, allTotal;
        private readonly Queue<KeyValuePair<LogLevel, string>> logQueue = new Queue<KeyValuePair<LogLevel, string>>();

        private CancellationTokenSource cts;
        private bool running;
        private bool closeRequested;
        private int logLines;

        public MainForm(string[] args)
        {
            Text = "ChopUnpack " + AppInfo.Version;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = SystemFonts.MessageBoxFont;
            try
            {
                // Use the icon embedded in the exe (if any) for the title bar and taskbar.
                Icon exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (exeIcon != null) Icon = exeIcon;
            }
            catch (Exception) { }
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(760, 600);
            MinimumSize = new Size(640, 520);
            AllowDrop = true;

            BuildLayout();
            WireEvents();

            if (args != null && args.Length >= 1 && File.Exists(args[0])) txtArchive.Text = args[0];
            if (args != null && args.Length >= 2) txtDest.Text = args[1];
            SuggestDestination();
            AppendLog(LogLevel.Info, "Choose an archive and a destination folder, then press Start.");
            AppendLog(LogLevel.Info, "Files are extracted from the END of the archive and cut off it one by one, so you only need free space for the largest file.");
        }

        // ------------------------------------------------------------------ layout

        private void BuildLayout()
        {
            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.Padding = new Padding(12);
            root.ColumnCount = 1;
            root.RowCount = 6;
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            // paths
            TableLayoutPanel paths = new TableLayoutPanel();
            paths.Dock = DockStyle.Top;
            paths.AutoSize = true;
            paths.ColumnCount = 3;
            paths.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            paths.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            paths.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            paths.RowCount = 2;
            AddPathRow(paths, 0, "Archive:", txtArchive, btnArchive);
            AddPathRow(paths, 1, "Extract to:", txtDest, btnDest);
            root.Controls.Add(paths, 0, 0);

            // options
            GroupBox options = new GroupBox();
            options.Text = "Options";
            options.Dock = DockStyle.Top;
            options.AutoSize = true;
            options.Padding = new Padding(8, 4, 8, 8);
            FlowLayoutPanel flow = new FlowLayoutPanel();
            flow.Dock = DockStyle.Fill;
            flow.AutoSize = true;
            flow.FlowDirection = FlowDirection.TopDown;
            flow.WrapContents = false;

            FlowLayoutPanel bufferRow = new FlowLayoutPanel();
            bufferRow.AutoSize = true;
            bufferRow.FlowDirection = FlowDirection.LeftToRight;
            bufferRow.Margin = new Padding(0);
            Label lblBuffer = new Label();
            lblBuffer.Text = "Keep at least this much free space (GB):";
            lblBuffer.AutoSize = true;
            lblBuffer.Anchor = AnchorStyles.Left;
            lblBuffer.Margin = new Padding(3, 6, 6, 3);
            numBuffer.Minimum = 0;
            numBuffer.Maximum = 100000;
            numBuffer.DecimalPlaces = 1;
            numBuffer.Increment = 0.5M;
            numBuffer.Value = 5;
            numBuffer.Width = 80;
            bufferRow.Controls.Add(lblBuffer);
            bufferRow.Controls.Add(numBuffer);

            chkCrc.Text = "Verify CRC-32 of every file before cutting it off the archive (recommended)";
            chkCrc.AutoSize = true;
            chkCrc.Checked = true;
            chkDelete.Text = "Delete the archive when everything has been extracted";
            chkDelete.AutoSize = true;
            chkDelete.Checked = true;

            flow.Controls.Add(bufferRow);
            flow.Controls.Add(chkCrc);
            flow.Controls.Add(chkDelete);
            options.Controls.Add(flow);
            root.Controls.Add(options, 0, 1);

            tips.SetToolTip(numBuffer, "A safety cushion: extraction stops instead of filling the drive below this amount.");
            tips.SetToolTip(chkCrc, "Slightly slower, but a damaged file is detected before anything is cut off the archive.");

            // buttons
            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Top;
            buttons.AutoSize = true;
            buttons.FlowDirection = FlowDirection.LeftToRight;
            btnStart.Text = "Start";
            btnStart.AutoSize = true;
            btnStart.Padding = new Padding(16, 3, 16, 3);
            btnCancel.Text = "Cancel";
            btnCancel.AutoSize = true;
            btnCancel.Padding = new Padding(16, 3, 16, 3);
            btnCancel.Enabled = false;
            buttons.Controls.Add(btnStart);
            buttons.Controls.Add(btnCancel);
            root.Controls.Add(buttons, 0, 2);

            // progress
            TableLayoutPanel prog = new TableLayoutPanel();
            prog.Dock = DockStyle.Top;
            prog.AutoSize = true;
            prog.ColumnCount = 2;
            prog.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            prog.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            lblStatus.Text = "Ready.";
            lblStatus.AutoEllipsis = true;
            lblStatus.Dock = DockStyle.Fill;
            lblStatus.Height = 20;
            prog.Controls.Add(lblStatus, 0, 0);
            prog.SetColumnSpan(lblStatus, 2);
            lblFile.Text = "This file";
            lblFile.AutoSize = true;
            lblFile.Anchor = AnchorStyles.Left;
            lblAll.Text = "Overall";
            lblAll.AutoSize = true;
            lblAll.Anchor = AnchorStyles.Left;
            foreach (ProgressBar pb in new ProgressBar[] { pbFile, pbAll })
            {
                pb.Minimum = 0;
                pb.Maximum = 1000;
                pb.Dock = DockStyle.Fill;
                pb.Margin = new Padding(6, 3, 3, 3);
            }
            prog.Controls.Add(lblFile, 0, 1);
            prog.Controls.Add(pbFile, 1, 1);
            prog.Controls.Add(lblAll, 0, 2);
            prog.Controls.Add(pbAll, 1, 2);
            root.Controls.Add(prog, 0, 3);

            // log
            txtLog.Dock = DockStyle.Fill;
            txtLog.ReadOnly = true;
            txtLog.BackColor = SystemColors.Window;
            txtLog.Font = new Font(FontFamily.GenericMonospace, 9F);
            txtLog.WordWrap = false;
            txtLog.ScrollBars = RichTextBoxScrollBars.Both;
            txtLog.DetectUrls = false;
            txtLog.Margin = new Padding(3, 8, 3, 3);
            root.Controls.Add(txtLog, 0, 4);

            // footer
            lnkAbout.AutoSize = true;
            lnkAbout.Text = "ChopUnpack " + AppInfo.Version + "  -  " + AppInfo.Copyright + "  -  MIT License  -  github.com/1-c/ChopUnpack";
            lnkAbout.Margin = new Padding(3, 6, 3, 0);
            root.Controls.Add(lnkAbout, 0, 5);

            AcceptButton = btnStart;
        }

        private void AddPathRow(TableLayoutPanel table, int row, string label, TextBox box, Button browse)
        {
            Label l = new Label();
            l.Text = label;
            l.AutoSize = true;
            l.Anchor = AnchorStyles.Left;
            l.Margin = new Padding(3, 8, 6, 8);
            box.Dock = DockStyle.Fill;
            box.Margin = new Padding(3, 6, 3, 6);
            browse.Text = "Browse...";
            browse.AutoSize = true;
            browse.Margin = new Padding(3, 4, 3, 4);
            table.Controls.Add(l, 0, row);
            table.Controls.Add(box, 1, row);
            table.Controls.Add(browse, 2, row);
        }

        private void WireEvents()
        {
            btnArchive.Click += delegate { BrowseArchive(); };
            btnDest.Click += delegate { BrowseDestination(); };
            btnStart.Click += StartClicked;
            btnCancel.Click += delegate { RequestCancel(); };
            lnkAbout.LinkClicked += delegate
            {
                try { Process.Start(new ProcessStartInfo(AppInfo.Url) { UseShellExecute = true }); }
                catch (Exception) { }
            };
            timer.Interval = 100;
            timer.Tick += delegate { RefreshUi(); };
            FormClosing += OnFormClosing;

            foreach (Control c in AllControls(this))
            {
                c.AllowDrop = true;
                c.DragEnter += OnDragEnter;
                c.DragDrop += OnDragDrop;
            }
            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;
        }

        private static IEnumerable<Control> AllControls(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                yield return c;
                foreach (Control inner in AllControls(c)) yield return inner;
            }
        }

        // ------------------------------------------------------------------ inputs

        private void BrowseArchive()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "Choose the archive";
                dlg.Filter = "Supported archives (*.zip;*.rar;*.tar;*.iso)|*.zip;*.rar;*.tar;*.iso|All files (*.*)|*.*";
                if (File.Exists(txtArchive.Text)) dlg.FileName = txtArchive.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    txtArchive.Text = dlg.FileName;
                    SuggestDestination();
                }
            }
        }

        private void BrowseDestination()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Choose the folder to extract into";
                dlg.ShowNewFolderButton = true;
                if (Directory.Exists(txtDest.Text)) dlg.SelectedPath = txtDest.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK) txtDest.Text = dlg.SelectedPath;
            }
        }

        private void SuggestDestination()
        {
            if (txtDest.Text.Trim().Length != 0) return;
            string a = txtArchive.Text.Trim().Trim('"');
            if (a.Length == 0 || !File.Exists(a)) return;
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(a));
                if (!string.IsNullOrEmpty(dir)) txtDest.Text = Path.Combine(dir, Path.GetFileNameWithoutExtension(a));
            }
            catch (Exception) { }
        }

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            if (!running && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            else e.Effect = DragDropEffects.None;
        }

        private void OnDragDrop(object sender, DragEventArgs e)
        {
            if (running) return;
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length == 0) return;
            if (Directory.Exists(paths[0]))
            {
                txtDest.Text = paths[0];
            }
            else if (File.Exists(paths[0]))
            {
                txtArchive.Text = paths[0];
                SuggestDestination();
            }
        }

        // ------------------------------------------------------------------ running

        private async void StartClicked(object sender, EventArgs e)
        {
            if (running) return;

            string archive = txtArchive.Text.Trim().Trim('"');
            string dest = txtDest.Text.Trim().Trim('"');
            if (archive.Length == 0 || !File.Exists(archive))
            {
                MessageBox.Show(this, "Please choose an existing archive file.", "ChopUnpack", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (dest.Length == 0)
            {
                MessageBox.Show(this, "Please choose the folder to extract into.", "ChopUnpack", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try { Path.GetFullPath(dest); }
            catch (Exception)
            {
                MessageBox.Show(this, "The destination folder is not a valid path.", "ChopUnpack", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string warning =
                "ChopUnpack extracts files from the END of the archive and permanently cuts each one off the archive as soon as it has been extracted and verified.\n\n"
                + "The archive file will be destroyed by this process and cannot be restored.\n\n"
                + "If you stop part-way, the files already extracted stay in the destination folder and the remaining ones stay in the (shortened) archive; "
                + "start again with the same archive to continue.\n\n"
                + "Files with the same names in the destination folder will be overwritten.\n\n"
                + "Continue?";
            if (MessageBox.Show(this, warning, "ChopUnpack - archive will be consumed", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            ExtractOptions options = new ExtractOptions();
            options.Archive = archive;
            options.Dest = dest;
            options.BufferBytes = (long)(numBuffer.Value * 1073741824M);
            options.VerifyCrc = chkCrc.Checked;
            options.DeleteArchiveWhenDone = chkDelete.Checked;

            ResetProgress();
            txtLog.Clear();
            logLines = 0;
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
                        string entered = AskPassword(result.WrongPassword);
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

            ShowResult(result);
            if (closeRequested) Close();
        }

        /// <summary>Asks for the archive's password. Returns null when the user gives up.</summary>
        private string AskPassword(bool wasWrong)
        {
            using (Form f = new Form())
            {
                f.Text = "ChopUnpack - password";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.MaximizeBox = false;
                f.MinimizeBox = false;
                f.ShowInTaskbar = false;
                f.ClientSize = new Size(380, 142);
                f.Font = Font;

                Label l = new Label();
                l.AutoSize = false;
                l.SetBounds(14, 12, 352, 36);
                l.Text = wasWrong ? "That password did not work. Enter the archive's password:" : "This archive is password-protected. Enter the password:";
                TextBox t = new TextBox();
                t.UseSystemPasswordChar = true;
                t.SetBounds(14, 52, 352, 24);
                CheckBox show = new CheckBox();
                show.Text = "Show password";
                show.AutoSize = true;
                show.Location = new Point(14, 82);
                show.CheckedChanged += delegate { t.UseSystemPasswordChar = !show.Checked; };
                Button ok = new Button();
                ok.Text = "OK";
                ok.DialogResult = DialogResult.OK;
                ok.SetBounds(206, 106, 78, 26);
                Button cancel = new Button();
                cancel.Text = "Cancel";
                cancel.DialogResult = DialogResult.Cancel;
                cancel.SetBounds(290, 106, 78, 26);
                f.Controls.AddRange(new Control[] { l, t, show, ok, cancel });
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                if (f.ShowDialog(this) != DialogResult.OK || t.Text.Length == 0) return null;
                return t.Text;
            }
        }

        private void ShowResult(ExtractionResult r)
        {
            string text;
            MessageBoxIcon icon;
            switch (r.Outcome)
            {
                case ExtractOutcome.Completed:
                    lblStatus.Text = "Done. " + r.Message;
                    pbAll.Value = pbAll.Maximum;
                    text = r.Message;
                    icon = MessageBoxIcon.Information;
                    break;
                case ExtractOutcome.NothingToDo:
                    lblStatus.Text = r.Message;
                    text = r.Message;
                    icon = MessageBoxIcon.Information;
                    break;
                case ExtractOutcome.Cancelled:
                    lblStatus.Text = "Stopped.";
                    text = r.Message;
                    icon = MessageBoxIcon.Warning;
                    break;
                default:
                    lblStatus.Text = "Stopped: " + r.Message;
                    text = r.Message + (r.Extracted > 0
                        ? "\n\n" + r.Extracted + " of " + r.Total + " files were extracted. Fix the problem and start again with the same archive to continue."
                        : "");
                    icon = MessageBoxIcon.Error;
                    break;
            }
            if (!closeRequested) MessageBox.Show(this, text, "ChopUnpack", MessageBoxButtons.OK, icon);
        }

        private void RequestCancel()
        {
            CancellationTokenSource c = cts;
            if (running && c != null)
            {
                btnCancel.Enabled = false;
                lblStatus.Text = "Stopping after the current block...";
                c.Cancel();
            }
        }

        private void SetRunning(bool value)
        {
            running = value;
            txtArchive.Enabled = !value;
            txtDest.Enabled = !value;
            btnArchive.Enabled = !value;
            btnDest.Enabled = !value;
            numBuffer.Enabled = !value;
            chkCrc.Enabled = !value;
            chkDelete.Enabled = !value;
            btnStart.Enabled = !value;
            btnCancel.Enabled = value;
            if (value) timer.Start();
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!running) return;
            DialogResult answer = MessageBox.Show(this,
                "Extraction is still running. Stop it and close?\n\nFiles already extracted stay in the destination folder; the rest stays in the shortened archive so you can continue later.",
                "ChopUnpack", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            e.Cancel = true;
            if (answer == DialogResult.Yes)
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

            pbFile.Value = fsz > 0 ? (int)Math.Min(1000L, fd * 1000L / fsz) : (idx > 0 ? 1000 : 0);
            pbAll.Value = at > 0 ? (int)Math.Min(1000L, (ad + (fsz > 0 && fd < fsz ? fd : 0)) * 1000L / at) : 0;
            if (idx > 0)
                lblStatus.Text = "File " + idx + " of " + total + ": " + name + "  (" + Fmt.Bytes(fd) + " / " + Fmt.Bytes(fsz) + ")";

            DrainLog(500);
        }

        /// <summary>Moves up to <paramref name="max"/> queued lines into the log box. Returns true if more are waiting.</summary>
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
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.ScrollToCaret();
            return more;
        }

        private void AppendLog(LogLevel level, string text)
        {
            Color color;
            switch (level)
            {
                case LogLevel.Error: color = Color.Firebrick; break;
                case LogLevel.Warning: color = Color.DarkGoldenrod; break;
                case LogLevel.Success: color = Color.SeaGreen; break;
                default: color = SystemColors.WindowText; break;
            }
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.SelectionLength = 0;
            txtLog.SelectionColor = color;
            txtLog.AppendText(text + "\n");
            logLines++;
            if (logLines > 5000)
            {
                int cut = txtLog.GetFirstCharIndexFromLine(1000);
                if (cut > 0)
                {
                    txtLog.Select(0, cut);
                    txtLog.SelectedText = "";
                    logLines -= 1000;
                }
            }
        }
    }
}
