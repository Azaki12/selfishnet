using System;
using System.Threading;

namespace NetControl
{
    /// <summary>
    /// One copy at a time: two instances both ARP-spoofing fight over the network and can overwrite
    /// each other's saved data. Opening the app again shows the copy that is already running.
    /// </summary>
    public static class SingleInstance
    {
        private const string MutexName = "NetControl.SingleInstance";
        private const string ShowName = "NetControl.Show";

        private static Mutex _held; // for the whole process, so a second copy sees it is taken

        public static bool TryAcquire()
        {
            try
            {
                _held = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
                return createdNew;
            }
            catch (UnauthorizedAccessException)
            {
                return false; // held by a copy running as administrator, while this one isn't
            }
            catch
            {
                return true; // couldn't check, so don't block the user from launching
            }
        }

        /// <summary>
        /// Asks the running copy to show its window. The event belongs to the asking side because a
        /// normal process may not signal an administrator's one; the running copy looks for it.
        /// </summary>
        public static void AskRunningCopyToShow()
        {
            if (!OperatingSystem.IsWindows()) return; // named events exist only there
            try
            {
                using var show = new EventWaitHandle(false, EventResetMode.ManualReset, ShowName);
                Thread.Sleep(2500);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[START] Couldn't reach the running copy: {ex.Message}");
            }
        }

        /// <summary>Whether another launch is currently asking for the window. Cheap; called every second.</summary>
        public static bool IsShowRequested()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                if (!EventWaitHandle.TryOpenExisting(ShowName, out EventWaitHandle show)) return false;
                show.Dispose();
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true; // it exists
            }
        }
    }
}
