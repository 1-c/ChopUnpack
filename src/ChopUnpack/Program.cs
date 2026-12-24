// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Reflection;
using System.Windows.Forms;

namespace ChopUnpack
{
    internal static class AppInfo
    {
        public const string Copyright = "Copyright (c) 2026 1-c";
        public const string Url = "https://github.com/1-c/ChopUnpack";

        public static string Title { get { return "ChopUnpack v" + Version; } }

        public static string Version
        {
            get
            {
                Assembly asm = typeof(AppInfo).Assembly;
                object[] attrs = asm.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
                string v = attrs.Length > 0 ? ((AssemblyInformationalVersionAttribute)attrs[0]).InformationalVersion : "";
                int plus = v.IndexOf('+');
                if (plus >= 0) v = v.Substring(0, plus);
                if (string.IsNullOrEmpty(v) || v.StartsWith("0.0.0", StringComparison.Ordinal)) v = "1.0.1";
                return v;
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += delegate (object sender, System.Threading.ThreadExceptionEventArgs e)
            {
                MessageBox.Show("Unexpected error:\n\n" + e.Exception.Message, AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            Application.Run(new MainForm(args));
        }
    }
}
