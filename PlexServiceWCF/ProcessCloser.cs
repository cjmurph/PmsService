#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Serilog;

namespace PlexServiceWCF
{
    /// <summary>
    /// Asks a process to close itself, with the same messages nssm uses
    /// </summary>
    internal static class ProcessCloser
    {
        private const uint WmClose = 0x0010;
        private const uint WmQuit = 0x0012;
        private const uint WmEndSession = 0x0016;
        // ENDSESSION_CLOSEAPP | ENDSESSION_CRITICAL | ENDSESSION_LOGOFF
        private static readonly IntPtr EndSessionFlags = new(unchecked((int)0xC0000001));
        // what Process.Kill sets
        private const int KilledExitCode = -1;
        private static readonly IntPtr HwndMessage = new(-3);

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr param);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? title);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetClassName(IntPtr window, StringBuilder name, int size);

        /// <summary>
        /// Ask the process to close, insist after half of the time and kill it at the end
        /// </summary>
        /// <returns>true if it didn't have to be killed</returns>
        internal static bool CloseOrKill(Process process, TimeSpan timeout)
        {
            if (!RequestClose(process.Id))
            {
                Log.Warning("The process has no window or message queue to send the close request to.");
                return WaitOrKill(process, TimeSpan.Zero);
            }

            var half = TimeSpan.FromMilliseconds(timeout.TotalMilliseconds / 2);
            if (!process.WaitForExit((int)half.TotalMilliseconds))
            {
                Log.Debug($"Process {process.Id} is still running after {half.TotalSeconds:0.#} seconds, asking again.");
                PostToWindows(process.Id, WmEndSession, new IntPtr(1), EndSessionFlags);
                QuitThreads(process.Id);
            }
            return WaitOrKill(process, half);
        }

        /// <summary>
        /// Ask the process to close. Its windows are asked first, a process without any gets the request through the message queues of its threads.
        /// </summary>
        /// <returns>false if there was nothing to send the request to</returns>
        internal static bool RequestClose(int processId)
        {
            return PostToWindows(processId, WmClose, IntPtr.Zero, IntPtr.Zero) || QuitThreads(processId);
        }

        /// <summary>
        /// Send a message to all top level windows of the process, hidden ones too. Process.CloseMainWindow only finds visible windows.
        /// Only windows on the desktop of the calling process can be reached.
        /// </summary>
        private static bool PostToWindows(int processId, uint message, IntPtr wParam, IntPtr lParam)
        {
            var windows = new List<string>();
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out var owner);
                if (owner == (uint)processId && PostMessage(window, message, wParam, lParam)) windows.Add(GetClassName(window));
                return true;
            }, IntPtr.Zero);
            Log.Debug($"Sent message 0x{message:X} to {windows.Count} windows of process {processId}: {string.Join(", ", windows)}");
            return windows.Count > 0;
        }

        /// <summary>
        /// Send WM_QUIT to all threads of the process that have a message queue
        /// </summary>
        private static bool QuitThreads(int processId)
        {
            var messageWindows = GetMessageOnlyWindows(processId);
            int total = 0, sent = 0;
            try
            {
                using var process = Process.GetProcessById(processId);
                foreach (ProcessThread thread in process.Threads)
                {
                    total++;
                    if (PostThreadMessage((uint)thread.Id, WmQuit, IntPtr.Zero, IntPtr.Zero)) sent++;
                }
            }
            catch (Exception ex)
            {
                Log.Debug("Unable to read the threads of the process: " + ex.Message);
            }

            Log.Debug($"Sent WM_QUIT to {sent} of {total} threads of process {processId}. Message only windows: " +
                      (messageWindows.Count > 0 ? string.Join(", ", messageWindows) : "none"));
            return sent > 0;
        }

        /// <summary>
        /// Class names of the message only windows, EnumWindows doesn't return them. They aren't meant to be closed from outside, this is just for the log.
        /// </summary>
        private static List<string> GetMessageOnlyWindows(int processId)
        {
            var names = new List<string>();
            var window = IntPtr.Zero;
            while ((window = FindWindowEx(HwndMessage, window, null, null)) != IntPtr.Zero)
            {
                GetWindowThreadProcessId(window, out var owner);
                if (owner != (uint)processId) continue;
                names.Add(GetClassName(window));
            }
            return names;
        }

        private static string GetClassName(IntPtr window)
        {
            var name = new StringBuilder(256);
            GetClassName(window, name, name.Capacity);
            return name.ToString();
        }

        /// <summary>
        /// Open the process again with a handle of its own, so it can be waited for while the original object gets disposed
        /// </summary>
        /// <returns>null if the process is already gone</returns>
        internal static Process? Reopen(Process process)
        {
            Process? copy = null;
            try
            {
                copy = Process.GetProcessById(process.Id);
                // the handle is only opened on first use, from then on the id can't be reused
                _ = copy.Handle;
                return copy;
            }
            catch (Exception ex)
            {
                Log.Debug("Unable to open the process: " + ex.Message);
                copy?.Dispose();
                return null;
            }
        }

        /// <summary>
        /// Wait for the process to exit on its own and kill it if it doesn't
        /// </summary>
        /// <returns>true if it didn't have to be killed</returns>
        internal static bool WaitOrKill(Process process, TimeSpan timeout)
        {
            // somebody else may have killed it in the meantime
            if (process.WaitForExit((int)timeout.TotalMilliseconds)) return process.ExitCode != KilledExitCode;

            Log.Warning($"Process {process.Id} didn't exit within {timeout.TotalSeconds:0.#} seconds, killing it.");
            process.Kill();
            process.WaitForExit(2000);
            return false;
        }
    }
}
