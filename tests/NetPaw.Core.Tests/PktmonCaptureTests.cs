using Xunit;
using NetPaw.Discovery;

namespace NetPaw.Tests;

/// <summary>The look-before-touch rules of the shared (service) capture path: pktmon state is machine-wide, and the
/// capture folder must be the service's own, not a junction a user planted.</summary>
public class PktmonCaptureTests
{
    [Fact]
    public void IdleWithNoFiltersIsNotBusy()
    {
        Assert.Null(PktmonCapture.BusyReason("Packet Monitor is not running.\r\n", "No filters.\r\n", 0));
        Assert.Null(PktmonCapture.BusyReason("Packet Monitor is not running.", "No filters configured.", 0));
    }

    [Fact]
    public void RunningCaptureIsBusyAndNamesIt()
    {
        var why = PktmonCapture.BusyReason("Packet Monitor is running.\r\n\r\nCapture Mode: All\r\n", "No filters.", 0);
        Assert.NotNull(why); Assert.Contains("capture is running", why); Assert.Contains("Packet Monitor is running", why);
    }

    [Fact]
    public void ForeignFiltersAreBusyButOurOwnAreNot()
    {
        const string header = "#   Name          Protocol   Port\r\n-   ----          --------   ----\r\n";
        Assert.Null(PktmonCapture.BusyReason("Packet Monitor is not running.", header + "1   NetPawLLDP    0x88CC\r\n2   NetPawCDP     01-00-0C-CC-CC-CC\r\n", 0));
        var why = PktmonCapture.BusyReason("Packet Monitor is not running.", header + "1   NetPawLLDP    0x88CC\r\n2   AdminDns      UDP        53\r\n", 0);
        Assert.NotNull(why); Assert.Contains("not set by NetPaw", why); Assert.Contains("AdminDns", why);
    }

    [Fact]
    public void TheFilterCheckFailsClosedOnAnythingItDoesNotKnow()
    {
        // t-a29cca (a), review of #170: in Shared mode a wrong "no filters" ends with 'pktmon filter remove', which
        // would also remove an admin's filters. So only empty output, the English line and a NetPaw-only table pass.
        const string idle = "Packet Monitor is not running.";
        Assert.Null(PktmonCapture.BusyReason(idle, "", 0));
        Assert.Null(PktmonCapture.BusyReason(idle, "\r\n", 0));
        // A non-zero exit is busy, also with output that would otherwise pass.
        var why = PktmonCapture.BusyReason(idle, "No filters.", 1);
        Assert.NotNull(why); Assert.Contains("exit 1", why);
        Assert.NotNull(PktmonCapture.BusyReason(idle, "", 5));
        // An error text, cut or changed output: busy.
        Assert.NotNull(PktmonCapture.BusyReason(idle, "Error: access is denied.", 0));
        Assert.NotNull(PktmonCapture.BusyReason(idle, "No filters.\r\nWarning: something else\r\n", 0));
        // Exact match only: a single line that merely begins with the phrase is not the message (review of #170).
        Assert.NotNull(PktmonCapture.BusyReason(idle, "No filters could be read: access is denied.", 0));
        Assert.Null(PktmonCapture.BusyReason(idle, "  no filters.  ", 0));
        // NOT MEASURED: this German text is invented for the test, not read from a de-DE pktmon. Until the VM run
        // (tools/harness/vm-verify.ps1, RESULT|pktmon-*) shows the real output, a localized message is busy.
        Assert.NotNull(PktmonCapture.BusyReason(idle, "Keine Filter vorhanden.\r\n", 0));
        // A table is read by its rows below the separator, whatever the header language (header also invented).
        const string de = "#   Name          Protokoll   Port\r\n-   ----          ---------   ----\r\n";
        Assert.Null(PktmonCapture.BusyReason(idle, de + "1   NetPawLLDP    0x88CC\r\n", 0));
        why = PktmonCapture.BusyReason(idle, de + "1   AdminDns      UDP        53\r\n", 0);
        Assert.NotNull(why); Assert.Contains("AdminDns", why);
    }

    [Fact]
    public void WorkDirMustExistAndMustNotBeAReparsePointNorHaveOne()
    {
        var root = Path.Combine(Path.GetTempPath(), "netpaw-tests", Path.GetRandomFileName());
        var real = Path.Combine(root, "real"); Directory.CreateDirectory(real);
        try
        {
            Assert.Null(PktmonCapture.WorkDirProblem(real));
            Assert.Contains("does not exist", PktmonCapture.WorkDirProblem(Path.Combine(root, "missing")));
            var link = Path.Combine(root, "capture");
            Directory.CreateSymbolicLink(link, real);                       // a user-planted junction stand-in
            Assert.Contains("is a reparse point", PktmonCapture.WorkDirProblem(link));
            var under = Path.Combine(link, "sub"); Directory.CreateDirectory(under);
            Assert.Contains("parent of capture folder", PktmonCapture.WorkDirProblem(under));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
    }
}
