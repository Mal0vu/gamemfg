using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace AIVideoFrameGeneration
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string runtime = Path.Combine(root, "runtime", "FrameGeneration");
            string executable = Path.Combine(runtime, "AIVideoFrameGeneration.Capture.exe");
            try
            {
                if (!File.Exists(executable))
                    throw new FileNotFoundException("The capture runtime is missing. Build the project with tools\\Build.ps1.");
                Environment.SetEnvironmentVariable("AVFG_PROJECT_ROOT", root);
                using (var job = new ProcessJob())
                using (Process child = job.Start(executable, runtime, args))
                {
                    child.WaitForExit();
                    Environment.ExitCode = child.ExitCode;
                }
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "AI Video Frame Generation", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Environment.ExitCode = 1;
            }
        }
    }
}
