using System.Xml.Linq;
using Xunit;

namespace NetControl.Tests
{
    public class StartWithWindowsTests
    {
        private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        private static string Value(XDocument task, string name) => task.Descendants(Ns + name).Single().Value;

        [Fact]
        public void Task_StartsThisAppInTheTray_AsAdministrator_ForThisUserOnly()
        {
            XDocument task = XDocument.Parse(StartWithWindows.TaskXml(@"C:\Apps & <Tools>\Net Control.exe", "S-1-5-21-1"));

            Assert.Equal(@"C:\Apps & <Tools>\Net Control.exe", Value(task, "Command"));
            Assert.Equal("--tray", Value(task, "Arguments"));
            if (OperatingSystem.IsWindows()) // Linux, where releases are tested, can't split a Windows path
                Assert.Equal(@"C:\Apps & <Tools>", Value(task, "WorkingDirectory"));
            Assert.Equal("HighestAvailable", Value(task, "RunLevel"));
            Assert.Equal("InteractiveToken", Value(task, "LogonType"));
            Assert.All(task.Descendants(Ns + "UserId"), u => Assert.Equal("S-1-5-21-1", u.Value));
            Assert.Equal(2, task.Descendants(Ns + "UserId").Count()); // the trigger and the account
        }

        [Fact]
        public void Task_IsNotStoppedOrSlowedByWindowsDefaults()
        {
            XDocument task = XDocument.Parse(StartWithWindows.TaskXml(@"C:\NetControl.exe", "S-1-5-21-1"));

            Assert.Equal("PT0S", Value(task, "ExecutionTimeLimit"));        // default: killed after 3 days
            Assert.Equal("false", Value(task, "DisallowStartIfOnBatteries")); // default: laptops skip it
            Assert.Equal("false", Value(task, "StopIfGoingOnBatteries"));
            Assert.Equal("4", Value(task, "Priority"));                     // default: below normal
        }
    }
}
