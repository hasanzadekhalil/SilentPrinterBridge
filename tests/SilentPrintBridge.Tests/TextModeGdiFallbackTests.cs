using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SilentPrintBridge.Models;
using SilentPrintBridge.Services;

namespace SilentPrintBridge.Tests;

/// <summary>
/// Regression tests for the 'print sent but nothing prints' bug (commit 8658524).
///
/// Root cause: text mode previously returned raw ESC/POS bytes that were sent
/// via Win32 RAW printing to every printer. Standard (non-thermal) printers
/// accepted the RAW data through the spooler without error, but could not
/// interpret ESC/POS commands, so nothing appeared on paper.
///
/// Fix: text mode now attempts RAW ESC/POS first and, when that fails, falls
/// back to GDI-based text printing via PrintDocument. PDF/XPS printers skip
/// RAW entirely and use GDI directly.
/// </summary>
public class TextModeGdiFallbackTests
{
    private readonly AppConfig _config;
    private readonly Mock<IGdiPrintFallback> _gdiFallback;
    private readonly StubRawPrinter _rawPrinter;
    private readonly PrinterDiscoveryStub _printerDiscovery;
    private readonly TextReceiptFormatter _textFormatter;
    private readonly Mock<PdfPrintService> _pdfService;

    public TextModeGdiFallbackTests()
    {
        _config = new AppConfig
        {
            Printer = new PrinterConfig
            {
                PrinterName = "TestPrinter",
                AllowPrinterOverride = true,
                AppendCutCommand = false,
                Encoding = "CP437",
                CharsPerLine58mm = 32,
                CharsPerLine80mm = 48
            },
            Server = new ServerConfig
            {
                MaxPayloadBytes = 1048576
            }
        };

        _gdiFallback = new Mock<IGdiPrintFallback>();
        _rawPrinter = new StubRawPrinter(NullLogger<Win32RawPrinter>.Instance);
        _printerDiscovery = new PrinterDiscoveryStub(NullLogger<PrinterDiscoveryService>.Instance);
        _textFormatter = new TextReceiptFormatter(NullLogger<TextReceiptFormatter>.Instance);
        _pdfService = new Mock<PdfPrintService>(NullLogger<PdfPrintService>.Instance, _config);
    }

    private PrintJobService CreateService()
    {
        return new PrintJobService(
            NullLogger<PrintJobService>.Instance,
            _config,
            _rawPrinter,
            _printerDiscovery,
            _textFormatter,
            _pdfService.Object,
            _gdiFallback.Object);
    }

    /// <summary>
    /// Reproduces the original bug: a standard printer where RAW succeeds at the
    /// spooler level but nothing actually prints. In the old code, no fallback
    /// existed — the service reported success without any paper output.
    ///
    /// With the fix, even when RAW reports success, the text mode path is handled
    /// entirely within ProcessTextMode. For non-PDF printers where RAW fails,
    /// the GDI fallback is invoked. This test verifies that when RAW fails, the
    /// GDI fallback IS called, preventing the silent-no-print scenario.
    /// </summary>
    [Fact]
    public void TextMode_RawFails_FallsBackToGdi_ReturnsSuccess()
    {
        _rawPrinter.ShouldSucceed = false;
        _gdiFallback.Setup(g => g.IsPdfPrinter(It.IsAny<string>())).Returns(false);
        _gdiFallback.Setup(g => g.PrintTextToPrinter(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(true);

        var request = new PrintRequest
        {
            Mode = "text",
            Data = "Hello receipt",
            PrinterName = "TestPrinter",
            Copies = 1
        };

        var response = CreateService().ProcessPrintRequest(request);

        Assert.True(response.Success, "Should succeed via GDI fallback when RAW fails");
        Assert.Equal("text", response.Mode);
        _gdiFallback.Verify(
            g => g.PrintTextToPrinter("TestPrinter", It.IsAny<string>(), It.IsAny<string>()),
            Times.Once,
            "GDI fallback must be invoked when RAW printing fails");
    }

    /// <summary>
    /// Verifies that when both RAW and GDI fail, the service correctly reports
    /// an error rather than silently claiming success.
    /// </summary>
    [Fact]
    public void TextMode_BothRawAndGdiFail_ReturnsError()
    {
        _rawPrinter.ShouldSucceed = false;
        _gdiFallback.Setup(g => g.IsPdfPrinter(It.IsAny<string>())).Returns(false);
        _gdiFallback.Setup(g => g.PrintTextToPrinter(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(false);

        var request = new PrintRequest
        {
            Mode = "text",
            Data = "Hello receipt",
            PrinterName = "TestPrinter",
            Copies = 1
        };

        var response = CreateService().ProcessPrintRequest(request);

        Assert.False(response.Success);
        Assert.Equal("PRINT_FAILED", response.ErrorCode);
    }

    /// <summary>
    /// When RAW printing succeeds (thermal printer scenario), GDI fallback
    /// should NOT be invoked — the original ESC/POS path is the correct one.
    /// </summary>
    [Fact]
    public void TextMode_RawSucceeds_NoGdiFallback()
    {
        _rawPrinter.ShouldSucceed = true;
        _gdiFallback.Setup(g => g.IsPdfPrinter(It.IsAny<string>())).Returns(false);

        var request = new PrintRequest
        {
            Mode = "text",
            Data = "Hello receipt",
            PrinterName = "TestPrinter",
            Copies = 1
        };

        var response = CreateService().ProcessPrintRequest(request);

        Assert.True(response.Success);
        _gdiFallback.Verify(
            g => g.PrintTextToPrinter(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()),
            Times.Never,
            "GDI fallback must NOT be invoked when RAW printing succeeds");
    }

    /// <summary>
    /// PDF/XPS printers should bypass RAW entirely and use GDI directly.
    /// This prevents the 'print sent but nothing prints' bug for virtual printers.
    /// </summary>
    [Fact]
    public void TextMode_PdfPrinter_UsesGdiDirectly_SkipsRaw()
    {
        _rawPrinter.ShouldSucceed = true; // RAW would succeed, but should not be called
        _gdiFallback.Setup(g => g.IsPdfPrinter("Microsoft Print to PDF")).Returns(true);
        _gdiFallback.Setup(g => g.PrintTextToPrinter("Microsoft Print to PDF", It.IsAny<string>(), It.IsAny<string>()))
            .Returns(true);

        var request = new PrintRequest
        {
            Mode = "text",
            Data = "Hello receipt",
            PrinterName = "Microsoft Print to PDF",
            Copies = 1
        };

        var response = CreateService().ProcessPrintRequest(request);

        Assert.True(response.Success);
        Assert.False(_rawPrinter.WasCalled, "RAW printing must NOT be used for PDF printers");
        _gdiFallback.Verify(
            g => g.PrintTextToPrinter("Microsoft Print to PDF", It.IsAny<string>(), It.IsAny<string>()),
            Times.Once);
    }

    /// <summary>
    /// Multi-copy regression: each copy should independently fall back to GDI
    /// when RAW fails, rather than failing the entire job on the first copy.
    /// </summary>
    [Fact]
    public void TextMode_MultipleCopies_RawFails_EachCopyFallsBackToGdi()
    {
        _rawPrinter.ShouldSucceed = false;
        _gdiFallback.Setup(g => g.IsPdfPrinter(It.IsAny<string>())).Returns(false);
        _gdiFallback.Setup(g => g.PrintTextToPrinter(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(true);

        var request = new PrintRequest
        {
            Mode = "text",
            Data = "Hello receipt",
            PrinterName = "TestPrinter",
            Copies = 3
        };

        var response = CreateService().ProcessPrintRequest(request);

        Assert.True(response.Success);
        Assert.Contains("3 copies", response.Message);
        _gdiFallback.Verify(
            g => g.PrintTextToPrinter("TestPrinter", It.IsAny<string>(), It.IsAny<string>()),
            Times.Exactly(3),
            "GDI fallback must be invoked for each copy when RAW fails");
    }

    /// <summary>
    /// If GDI fails on one of multiple copies, the service should report
    /// failure with the specific copy number.
    /// </summary>
    [Fact]
    public void TextMode_MultipleCopies_GdiFailsOnSecondCopy_ReportsFailure()
    {
        _rawPrinter.ShouldSucceed = false;
        _gdiFallback.Setup(g => g.IsPdfPrinter(It.IsAny<string>())).Returns(false);

        int callCount = 0;
        _gdiFallback.Setup(g => g.PrintTextToPrinter(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(() => ++callCount != 2); // fail on second call

        var request = new PrintRequest
        {
            Mode = "text",
            Data = "Hello receipt",
            PrinterName = "TestPrinter",
            Copies = 3
        };

        var response = CreateService().ProcessPrintRequest(request);

        Assert.False(response.Success);
        Assert.Equal("PRINT_FAILED", response.ErrorCode);
        Assert.Contains("copy 2", response.Error);
    }

    /// <summary>
    /// ESC/POS mode should remain unaffected by the GDI fallback changes.
    /// It always uses RAW printing without any fallback.
    /// </summary>
    [Fact]
    public void EscPosMode_UsesRawOnly_NoGdiFallback()
    {
        _rawPrinter.ShouldSucceed = true;

        var request = new PrintRequest
        {
            Mode = "escpos",
            Data = "Hello",
            Encoding = "utf-8",
            PrinterName = "TestPrinter",
            Copies = 1
        };

        var response = CreateService().ProcessPrintRequest(request);

        Assert.True(response.Success);
        Assert.True(_rawPrinter.WasCalled);
        _gdiFallback.Verify(
            g => g.PrintTextToPrinter(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()),
            Times.Never,
            "GDI fallback must never be used for ESC/POS mode");
    }

    /// <summary>
    /// Stub that overrides Win32RawPrinter to avoid P/Invoke calls in tests.
    /// </summary>
    private class StubRawPrinter : Win32RawPrinter
    {
        public bool ShouldSucceed { get; set; } = true;
        public bool WasCalled { get; private set; }

        public StubRawPrinter(ILogger<Win32RawPrinter> logger) : base(logger) { }

        public override PrintResult SendBytesToPrinter(string printerName, byte[] data, string jobName)
        {
            WasCalled = true;
            return new PrintResult
            {
                Success = ShouldSucceed,
                BytesWritten = ShouldSucceed ? data.Length : 0,
                Message = ShouldSucceed ? "OK" : "RAW print failed"
            };
        }
    }

    /// <summary>
    /// Stub that overrides PrinterDiscoveryService to avoid real printer enumeration.
    /// </summary>
    private class PrinterDiscoveryStub : PrinterDiscoveryService
    {
        public PrinterDiscoveryStub(ILogger<PrinterDiscoveryService> logger) : base(logger) { }

        public override bool PrinterExists(string printerName) => true;
    }
}
