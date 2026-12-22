using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Diagnostics;
using Xunit;

namespace CampusPrint.Gatekeeper.Core.Tests;

public sealed class DiagnosticsAndAclTests
{
    private const string SampleEvent307Xml = """
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
          <System>
            <Provider Name="Microsoft-Windows-PrintService" Guid="{747ef6fd-e535-4d16-b510-42c90f6873a1}" />
            <EventID>307</EventID>
            <TimeCreated SystemTime="2026-12-06T10:15:30.1234567Z" />
            <EventRecordID>1042</EventRecordID>
          </System>
          <UserData>
            <DocumentPrinted xmlns="http://manifests.microsoft.com/win/2004/08/windows/printing">
              <Param1>42</Param1>
              <Param2>CONFIDENTIAL_EXAM_ANSWERS.pdf</Param2>
              <Param3>kioskuser</Param3>
              <Param4>KIOSK-01</Param4>
              <Param5>HP M751-BW</Param5>
              <Param6>10.10.10.50</Param6>
              <Param7>98304</Param7>
              <Param8>5</Param8>
            </DocumentPrinted>
          </UserData>
        </Event>
        """;

    [Fact]
    public void Event307Parser_StripsDocumentName_And_RejectsNon307()
    {
        Assert.True(Event307XmlParser.TryParse(SampleEvent307Xml, out var rec));
        Assert.NotNull(rec);
        Assert.Equal(1042, rec.EventRecordId);
        Assert.Equal(42, rec.WindowsJobId);
        Assert.Equal("HP M751-BW", rec.PrinterName);
        Assert.Equal("10.10.10.50", rec.PortName);
        Assert.Equal(98304, rec.SizeBytes);
        Assert.Equal(5, rec.PagesPrinted);

        var serialized = JsonSerializer.Serialize(rec);
        Assert.DoesNotContain("CONFIDENTIAL_EXAM_ANSWERS", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DocumentName", serialized, StringComparison.OrdinalIgnoreCase);

        var non307 = SampleEvent307Xml.Replace("<EventID>307</EventID>", "<EventID>805</EventID>");
        Assert.False(Event307XmlParser.TryParse(non307, out _));
    }

    [Fact]
    public void Correlator_EmitsRawComparisonCsv_WithoutAssumingTotalPagesTimesDmCopies()
    {
        var t0 = new DateTimeOffset(2026, 12, 6, 10, 15, 20, TimeSpan.Zero);
        var samples = new List<SpoolerSampleRecord>
        {
            new(t0, "HP M751-BW", 42, 5, 0, 0x1900, 3, 2, 1, 9, 1, 0x8, "SPOOLING", "POLL_OR_NOTIFY"),
            new(t0.AddSeconds(5), "HP M751-BW", 42, 5, 5, 0x1900, 3, 2, 1, 9, 1, 0x80, "PRINTED", "POLL_OR_NOTIFY")
        };

        Assert.True(Event307XmlParser.TryParse(SampleEvent307Xml, out var ev307));
        var rows = SpoolerEventCorrelator.Correlate(samples, [ev307!]);
        Assert.Single(rows);
        Assert.Equal(5, rows[0].SpoolerTotalPagesRaw);
        Assert.Equal((short)3, rows[0].SpoolerDmCopiesRaw);
        Assert.Equal(5, rows[0].Event307PagesRaw);

        using var sw = new StringWriter();
        SpoolerEventCorrelator.WriteCorrelationCsv(rows, sw);
        var csv = sw.ToString();

        // Must preserve raw fields (5 and 3) without writing any computed "15"
        Assert.Contains("physical_sheets_observed_by_tester", csv);
        var dataLine = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)[1];
        Assert.DoesNotContain(",15,", dataLine);
    }

    [Fact]
    public void PrinterAclHelper_BackupVerify_RemoveAllow_DenySid_GuardsAndRestore()
    {
        const string original = "O:BAG:SYD:AI(A;;0xf000c;;;BA)(A;;0xf000c;;;SY)(A;;0x20008;;;WD)(A;;SW;;;BU)";
        var now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

        var backup = PrinterAclSddlHelper.CreateBackup("HP M751-BW", "KIOSK-01", original, now);
        PrinterAclSddlHelper.VerifyBackup(backup, "HP M751-BW");

        // Wrong printer or tampered SDDL must fail verification
        Assert.Throws<InvalidOperationException>(() => PrinterAclSddlHelper.VerifyBackup(backup, "OTHER-PRINTER"));
        var tampered = backup with { OriginalSddl = original.Replace("WD", "AN") };
        Assert.Throws<InvalidOperationException>(() => PrinterAclSddlHelper.VerifyBackup(tampered, "HP M751-BW"));

        // Safety guard against locking out SYSTEM or Administrators
        Assert.Throws<InvalidOperationException>(() =>
            PrinterAclSddlHelper.BuildTestLockSddl(original, AclTestLockMode.DenySid, ["SY"]));
        Assert.Throws<InvalidOperationException>(() =>
            PrinterAclSddlHelper.BuildTestLockSddl(original, AclTestLockMode.RemoveAllow, ["BA"]));
        Assert.Throws<InvalidOperationException>(() =>
            PrinterAclSddlHelper.BuildTestLockSddl(original, AclTestLockMode.DenySid, ["S-1-5-32-544"]));

        // RemoveAllow mode: WD keeps 0x20000 (READ_CONTROL only), BU print-only ACE removed, BA/SY preserved
        var removeResult = PrinterAclSddlHelper.BuildTestLockSddl(original, AclTestLockMode.RemoveAllow, ["WD", "BU"]);
        Assert.Contains("(A;;0xf000c;;;BA)", removeResult.AfterSddl);
        Assert.Contains("(A;;0xf000c;;;SY)", removeResult.AfterSddl);
        Assert.Contains("(A;;0x20000;;;WD)", removeResult.AfterSddl);
        Assert.DoesNotContain(";;;BU)", removeResult.AfterSddl);

        // DenySid mode: prepends explicit DENY 0x8 ACE ahead of ALLOW ACEs
        var denyResult = PrinterAclSddlHelper.BuildTestLockSddl(original, AclTestLockMode.DenySid, ["BU"]);
        int denyIdx = denyResult.AfterSddl.IndexOf("(D;;0x00000008;;;BU)", StringComparison.Ordinal);
        int allowIdx = denyResult.AfterSddl.IndexOf("(A;;", StringComparison.Ordinal);
        Assert.True(denyIdx >= 0 && denyIdx < allowIdx);

        // Exact restore matches original byte-for-byte
        Assert.Equal(original, backup.OriginalSddl);
    }

    [Fact]
    public void PrinterAclHelper_HandlesRealWindowsPrinterSddlWithCreatorOwner_And_TryParseFallback()
    {
        // Typical real Windows printer SDDL including Creator Owner (CO) OIIO ACE and composite tokens
        const string realWindowsSddl =
            "O:BAG:SYD:PAI(A;;LCSWSDRCWDWO;;;BA)(A;OIIO;RPWPSDRCWDWO;;;CO)(A;;SWRC;;;WD)(A;;FA;;;SY)";

        var res = PrinterAclSddlHelper.BuildTestLockSddl(realWindowsSddl, AclTestLockMode.RemoveAllow, ["WD"]);
        Assert.Contains("(A;;LCSWSDRCWDWO;;;BA)", res.AfterSddl);
        Assert.Contains("(A;OIIO;RPWPSDRCWDWO;;;CO)", res.AfterSddl);
        Assert.Contains("(A;;FA;;;SY)", res.AfterSddl);
        Assert.Contains("(A;;0x20000;;;WD)", res.AfterSddl);

        Assert.True(PrinterAclSddlHelper.TryParseAccessMask("FA", out var faMask));
        Assert.Equal(0x001F01FFu, faMask);

        Assert.False(PrinterAclSddlHelper.TryParseAccessMask("ZZ", out _));
        Assert.False(PrinterAclSddlHelper.TryParseAccessMask("BAD_LEN", out _));
    }
}
