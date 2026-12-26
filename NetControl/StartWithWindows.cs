using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Xml.Linq;

namespace NetControl
{
    /// <summary>
    /// Starts the app in the tray when the user signs in to Windows. This is a scheduled task and not
    /// a registry "Run" entry, because Windows starts those without administrator rights and the app
    /// can't control the network without them. A task also needs no permission prompt at each sign-in.
    /// </summary>
    public static class StartWithWindows
    {
        /// <summary>Starts hidden in the tray.</summary>
        public const string TrayArg = "--tray";

        private const string TaskName = "NetControl";
        private const int CreateOrUpdate = 6;
        private const int LogonInteractiveToken = 3;

        /// <summary>Whether sign-in starts this copy of the app. False if it points to a moved or deleted copy.</summary>
        [SupportedOSPlatform("windows")]
        public static bool IsEnabled()
        {
            try
            {
                dynamic task = RootFolder().GetTask(TaskName);
                string xml = task.Xml;
                XNamespace ns = XDocument.Parse(xml).Root.Name.Namespace;
                string command = XDocument.Parse(xml).Root.Element(ns + "Actions")?.Element(ns + "Exec")?.Element(ns + "Command")?.Value;
                return task.Enabled && string.Equals(command?.Trim('"'), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        /// <summary>Turns it on for this copy of the app, or off. Needs administrator rights.</summary>
        [SupportedOSPlatform("windows")]
        public static void Set(bool on)
        {
            dynamic root = RootFolder();
            if (on)
            {
                using WindowsIdentity user = WindowsIdentity.GetCurrent();
                root.RegisterTask(TaskName, TaskXml(Environment.ProcessPath, user.User.Value), CreateOrUpdate, null, null, LogonInteractiveToken);
                return;
            }
            try { root.DeleteTask(TaskName, 0); }
            catch (FileNotFoundException) { } // already off
        }

        [SupportedOSPlatform("windows")]
        private static dynamic RootFolder()
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true));
            service.Connect();
            return service.GetFolder("\\");
        }

        public static string TaskXml(string appPath, string userSid)
        {
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            // Windows' defaults are for maintenance jobs: stop after 3 days, skip on battery, low priority.
            return new XElement(ns + "Task", new XAttribute("version", "1.2"),
                new XElement(ns + "RegistrationInfo",
                    new XElement(ns + "Description", "Starts NetControl in the tray at sign-in. Turn it off in NetControl's settings.")),
                new XElement(ns + "Triggers",
                    new XElement(ns + "LogonTrigger",
                        new XElement(ns + "Enabled", true),
                        new XElement(ns + "UserId", userSid))),
                new XElement(ns + "Principals",
                    new XElement(ns + "Principal", new XAttribute("id", "Author"),
                        new XElement(ns + "UserId", userSid),
                        new XElement(ns + "LogonType", "InteractiveToken"),
                        new XElement(ns + "RunLevel", "HighestAvailable"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", false),
                    new XElement(ns + "StopIfGoingOnBatteries", false),
                    new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(ns + "Priority", 4)),
                new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                    new XElement(ns + "Exec",
                        new XElement(ns + "Command", appPath),
                        new XElement(ns + "Arguments", TrayArg),
                        new XElement(ns + "WorkingDirectory", appPath[..appPath.LastIndexOf('\\')])))).ToString();
        }
    }
}
