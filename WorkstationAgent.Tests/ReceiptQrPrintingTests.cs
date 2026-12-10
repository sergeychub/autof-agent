using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WorkstationAgent.Configuration;
using WorkstationAgent.Models;
using WorkstationAgent.Printing;
using ZXing;
using ZXing.Common;

namespace WorkstationAgent.Tests;

[TestClass]
public sealed class ReceiptQrPrintingTests
{
    private const string ReceiptUrl = "https://example.com/receipt?MAC:" +
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
        ";DT:10-12-2026T13:40:00;FR:TEST;SUM:1200.00;FN:0000000000";
    private static readonly byte[] NativeCommand = [0x1D, 0x28, 0x6B];
    private static readonly byte[] ImageCommand = [0x1D, 0x76, 0x30, 0x00];

    [TestMethod]
    public void NativeQrRemainsTheDefault()
    {
        var settings = new AgentSettings();
        settings.ReceiptPrinter.RasterQrModuleSize = 6;
        var bytes = Build(settings, 3, 48);
        Assert.IsTrue(bytes.AsSpan().IndexOf(NativeCommand) >= 0);
        Assert.AreEqual(-1, bytes.AsSpan().IndexOf(ImageCommand));
    }

    [TestMethod]
    [DataRow(0, 12, 50)]
    [DataRow(6, 3, 48)]
    public void RasterQrFitsThePaperAndPreservesThePayloadAndQuietZone(
        int printerModuleSize, int documentModuleSize, int errorCorrection)
    {
        var settings = new AgentSettings();
        settings.ReceiptPrinter.RasterQrCodes = true;
        settings.ReceiptPrinter.RasterQrModuleSize = printerModuleSize > 0 ? printerModuleSize : null;
        settings.ReceiptPrinter.MaxImageWidthDots = 384;
        var bytes = Build(settings.Clone(), documentModuleSize, errorCorrection);
        var image = bytes.AsSpan().IndexOf(ImageCommand);
        Assert.IsTrue(image >= 3);
        Assert.AreEqual(-1, bytes.AsSpan().IndexOf(NativeCommand));
        Assert.AreEqual(-1, bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(ReceiptUrl)));
        CollectionAssert.AreEqual(new byte[] { 0x1B, 0x61, 0x02 }, bytes[(image - 3)..image]);

        var stride = bytes[image + 4] + (bytes[image + 5] << 8);
        var height = bytes[image + 6] + (bytes[image + 7] << 8);
        var width = stride * 8;
        Assert.IsTrue(width <= 384);
        Assert.AreEqual((height + 7) / 8, stride);

        var pixels = new byte[height * width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var packed = bytes[image + 8 + y * stride + x / 8];
                pixels[y * width + x] = (packed & (0x80 >> (x % 8))) == 0 ? (byte)255 : (byte)0;
            }
        }

        CollectionAssert.AreEqual(Enumerable.Repeat((byte)255, width).ToArray(), pixels[..width]);
        if (printerModuleSize > 0)
        {
            Assert.AreEqual(4 * printerModuleSize, Array.IndexOf(pixels, (byte)0) / width);
        }
        var source = new RGBLuminanceSource(pixels, width, height, RGBLuminanceSource.BitmapFormat.Gray8);
        var result = new ZXing.QrCode.QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(source)));
        Assert.AreEqual(ReceiptUrl, result?.Text);
    }

    private static byte[] Build(AgentSettings settings, int documentModuleSize, int errorCorrection)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var builder = new EscPosDocumentBuilder(new EscPosImageRenderer());
        return builder.Build(settings, new PrintDocument
        {
            Blocks =
            [
                new PrintDocumentBlock
                {
                    Type = "qr", Content = ReceiptUrl, Align = "right", ModuleSize = documentModuleSize, ErrorCorrection = errorCorrection
                }
            ]
        });
    }
}
