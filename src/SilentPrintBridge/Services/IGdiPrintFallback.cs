namespace SilentPrintBridge.Services;

public interface IGdiPrintFallback
{
    bool IsPdfPrinter(string printerName);
    bool PrintTextToPrinter(string printerName, string text, string jobName);
}

public class GdiPrintFallback : IGdiPrintFallback
{
    public bool IsPdfPrinter(string printerName)
    {
        return PdfPrinterHelper.IsPdfPrinter(printerName);
    }

    public bool PrintTextToPrinter(string printerName, string text, string jobName)
    {
        return PdfPrinterHelper.PrintTextToPrinter(printerName, text, jobName);
    }
}
