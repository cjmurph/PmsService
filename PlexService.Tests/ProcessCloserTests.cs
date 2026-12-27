using System;
using System.Diagnostics;
using System.Text;
using PlexServiceWCF;
using Xunit;

namespace PlexService.Tests
{
    public class ProcessCloserTests
    {
        private const int CleanExit = 42;

        // like plex: a top level window that is never shown. Exits with a known code when it is asked to close.
        private const string HiddenWindow = @"
Add-Type -AssemblyName System.Windows.Forms
$form = New-Object System.Windows.Forms.Form
$form.add_FormClosing({ param($s, $e) if (IGNORE) { $e.Cancel = $true } else { [Environment]::Exit(42) } })
$null = $form.Handle
[Console]::Out.WriteLine('ready')
[System.Windows.Forms.Application]::Run()";

        // plex started with -noninteractive has no window at all, just a message loop
        private const string MessageLoop = @"
Add-Type -TypeDefinition '
using System; using System.Runtime.InteropServices;
public static class Loop {
    [StructLayout(LayoutKind.Sequential)] public struct Msg { public IntPtr Window; public uint Message; public IntPtr W; public IntPtr L; public uint Time; public int X; public int Y; }
    [DllImport(""user32.dll"")] static extern int GetMessage(out Msg m, IntPtr window, uint min, uint max);
    [DllImport(""user32.dll"")] static extern bool PeekMessage(out Msg m, IntPtr window, uint min, uint max, uint remove);
    public static void Run() {
        Msg m;
        PeekMessage(out m, IntPtr.Zero, 0, 0, 0);
        Console.Out.WriteLine(""ready"");
        while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { }
        Environment.Exit(42);
    }
}'
[Loop]::Run()";

        private static Process StartScript(string script)
        {
            var process = Process.Start(new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -STA -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            });
            Assert.Equal("ready", process.StandardOutput.ReadLine());
            return process;
        }

        private static void Cleanup(Process process)
        {
            if (!process.HasExited) process.Kill();
            process.Dispose();
        }

        [Fact]
        public void A_process_with_a_hidden_window_closes_on_its_own()
        {
            var process = StartScript(HiddenWindow.Replace("IGNORE", "$false"));
            try
            {
                Assert.True(ProcessCloser.RequestClose(process.Id));
                Assert.True(ProcessCloser.WaitOrKill(process, TimeSpan.FromSeconds(15)));
                Assert.Equal(CleanExit, process.ExitCode);
            }
            finally
            {
                Cleanup(process);
            }
        }

        [Fact]
        public void A_process_without_a_window_closes_on_its_own()
        {
            var process = StartScript(MessageLoop);
            try
            {
                Assert.True(ProcessCloser.RequestClose(process.Id));
                Assert.True(ProcessCloser.WaitOrKill(process, TimeSpan.FromSeconds(15)));
                Assert.Equal(CleanExit, process.ExitCode);
            }
            finally
            {
                Cleanup(process);
            }
        }

        [Fact]
        public void A_process_that_ignores_the_request_is_killed()
        {
            var process = StartScript(HiddenWindow.Replace("IGNORE", "$true"));
            try
            {
                Assert.True(ProcessCloser.RequestClose(process.Id));
                Assert.False(ProcessCloser.WaitOrKill(process, TimeSpan.FromSeconds(1)));
                Assert.True(process.HasExited);
                Assert.NotEqual(CleanExit, process.ExitCode);
            }
            finally
            {
                Cleanup(process);
            }
        }

        [Fact]
        public void A_process_that_ignores_the_first_request_is_asked_again()
        {
            var process = StartScript(HiddenWindow.Replace("IGNORE", "$true"));
            try
            {
                Assert.True(ProcessCloser.CloseOrKill(process, TimeSpan.FromSeconds(16)));
            }
            finally
            {
                Cleanup(process);
            }
        }

        [Fact]
        public void A_process_killed_by_somebody_else_did_not_close_cleanly()
        {
            var process = StartScript(MessageLoop);
            using var copy = ProcessCloser.Reopen(process);
            try
            {
                process.Kill();
                Assert.False(ProcessCloser.WaitOrKill(copy, TimeSpan.FromSeconds(5)));
            }
            finally
            {
                Cleanup(process);
            }
        }

        [Fact]
        public void A_reopened_process_outlives_the_original_object()
        {
            var process = StartScript(HiddenWindow.Replace("IGNORE", "$false"));
            using var copy = ProcessCloser.Reopen(process);
            try
            {
                Assert.NotNull(copy);
                process.Dispose();
                ProcessCloser.RequestClose(copy.Id);
                Assert.True(ProcessCloser.WaitOrKill(copy, TimeSpan.FromSeconds(15)));
            }
            finally
            {
                if (copy is { HasExited: false }) copy.Kill();
            }
        }
    }
}
