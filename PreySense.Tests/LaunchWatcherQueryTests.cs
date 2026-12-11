using System.Management;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Frontend.ViewModels;

namespace PreySense.Tests;

[TestClass]
public sealed class LaunchWatcherQueryTests
{
    [TestMethod]
    public void ProcessStartQuery_IsAcceptedByTheWqlParser()
    {
        // A property list ("SELECT ProcessID, SessionID FROM ...") threw "Invalid parameter" here, so RTX Guard's
        // app-start watcher never started. Parsing only: starting the watcher needs admin.
        var query = new WqlEventQuery(MainViewModel.ProcessStartQuery);
        Assert.AreEqual("Win32_ProcessStartTrace", query.EventClassName);
    }
}
