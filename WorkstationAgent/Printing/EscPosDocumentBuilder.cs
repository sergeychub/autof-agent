using System.Drawing;
using System.Text;
using WorkstationAgent.Configuration;
using WorkstationAgent.Models;
using ZXing;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace WorkstationAgent.Printing;

internal sealed class EscPosDocumentBuilder
{
    private const byte Xp58Windows1251CharacterTable = 23;
    private readonly EscPosImageRenderer _imageRenderer;

    public EscPosDocumentBuilder(EscPosImageRenderer imageRenderer)
    {
        _imageRenderer = imageRenderer;
    }

    public byte[] Build(AgentSettings settings, PrintDocument document)
    {
        var encoding = Encoding.GetEncoding("windows-1251");
        using var stream = new MemoryStream();
        Write(stream, 0x1B, 0x40);
        Write(stream, 0x1B, 0x74, Xp58Windows1251CharacterTable);

        foreach (var block in document.Blocks)
        {
            switch (block.Type?.Trim().ToLowerInvariant())
            {
                case "text":
                    WriteAlign(stream, block.Align);
                    WriteEmphasis(stream, block.Emphasis == true);
                    WriteText(stream, encoding, (block.Text ?? string.Empty) + Environment.NewLine);
                    WriteEmphasis(stream, false);
                    WriteAlign(stream, "left");
                    break;

                case "image-base64":
                    if (!string.IsNullOrWhiteSpace(block.Base64Image))
                    {
                        _imageRenderer.WriteImageFromBase64(stream, ApplyBlockSettings(settings, block), block.Base64Image);
                        Write(stream, 0x1B, 0x74, Xp58Windows1251CharacterTable);
                    }
                    break;

                case "qr":
                    if (!string.IsNullOrWhiteSpace(block.Content))
                    {
                        if (settings.ReceiptPrinter.RasterQrCodes)
                        {
                            WriteRasterQr(stream, ApplyBlockSettings(settings, block), block);
                        }
                        else
                        {
                            WriteAlign(stream, block.Align ?? "center");
                            WriteQr(stream, block.Content, block.ModuleSize ?? 5, block.ErrorCorrection ?? 49);
                        }
                        WriteAlign(stream, "left");
                        Write(stream, 0x1B, 0x74, Xp58Windows1251CharacterTable);
                    }
                    break;

                case "barcode":
                    if (!string.IsNullOrWhiteSpace(block.Content))
                    {
                        WriteAlign(stream, block.Align ?? "center");
                        WriteBarcode(stream, block.Content, block.BarcodeType, block.Width ?? 2);
                        WriteAlign(stream, "left");
                        Write(stream, 0x1B, 0x74, Xp58Windows1251CharacterTable);
                    }
                    break;

                case "feed":
                    for (var i = 0; i < Math.Max(0, block.Lines ?? 1); i++)
                    {
                        WriteText(stream, encoding, Environment.NewLine);
                    }
                    break;

                case "rule":
                    var width = Math.Max(1, block.Width ?? 30);
                    var character = string.IsNullOrWhiteSpace(block.Character) ? "-" : block.Character![..1];
                    WriteText(stream, encoding, new string(character[0], width) + Environment.NewLine);
                    break;
            }
        }

        return stream.ToArray();
    }

    private static AgentSettings ApplyBlockSettings(AgentSettings settings, PrintDocumentBlock block)
    {
        var clone = settings.Clone();
        clone.ReceiptPrinter.MaxImageWidthDots = block.MaxWidthDots ?? settings.ReceiptPrinter.MaxImageWidthDots;
        return clone;
    }

    private static void WriteAlign(Stream stream, string? align)
    {
        Write(stream, 0x1B, 0x61, GetAlignment(align));
    }

    private static byte GetAlignment(string? align) => align?.Trim().ToLowerInvariant() switch
    {
        "center" => 1,
        "right" => 2,
        _ => 0
    };

    private static void WriteEmphasis(Stream stream, bool enabled)
    {
        Write(stream, 0x1B, 0x45, enabled ? (byte)1 : (byte)0);
    }

    private static void WriteQr(Stream stream, string content, int moduleSize, int errorCorrection)
    {
        var data = Encoding.UTF8.GetBytes(content.Trim());
        if (data.Length == 0)
        {
            return;
        }

        var storeLength = data.Length + 3;
        Write(stream, 0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x43, (byte)moduleSize);
        Write(stream, 0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x45, (byte)errorCorrection);
        Write(stream, 0x1D, 0x28, 0x6B, (byte)(storeLength & 0xFF), (byte)((storeLength >> 8) & 0xFF), 0x31, 0x50, 0x30);
        stream.Write(data, 0, data.Length);
        Write(stream, 0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x51, 0x30, 0x0A);
    }

    private void WriteRasterQr(Stream stream, AgentSettings settings, PrintDocumentBlock block)
    {
        var level = block.ErrorCorrection switch
        {
            48 => ErrorCorrectionLevel.L,
            50 => ErrorCorrectionLevel.Q,
            51 => ErrorCorrectionLevel.H,
            _ => ErrorCorrectionLevel.M
        };
        var modules = new QRCodeWriter().encode(block.Content!.Trim(), BarcodeFormat.QR_CODE, 0, 0,
            new Dictionary<EncodeHintType, object>
            {
                [EncodeHintType.CHARACTER_SET] = "UTF-8",
                [EncodeHintType.ERROR_CORRECTION] = level,
                [EncodeHintType.MARGIN] = 4
            });
        // The matrix already includes the four-module quiet zone. Keep whole printer dots per module.
        var maxModuleSize = settings.ReceiptPrinter.MaxImageWidthDots / modules.Width;
        if (maxModuleSize < 1)
        {
            throw new InvalidOperationException("The QR code does not fit the configured receipt width.");
        }

        var requested = settings.ReceiptPrinter.RasterQrModuleSize ?? block.ModuleSize ?? 5;
        var dots = Math.Clamp(requested, 1, maxModuleSize);
        using var bitmap = new Bitmap(modules.Width * dots, modules.Height * dots);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            for (var y = 0; y < modules.Height; y++)
            {
                for (var x = 0; x < modules.Width; x++)
                {
                    if (modules[x, y])
                    {
                        graphics.FillRectangle(Brushes.Black, x * dots, y * dots, dots, dots);
                    }
                }
            }
        }
        _imageRenderer.WriteImage(stream, settings, bitmap, EscPosImageRenderer.MonochromeMode.Threshold180,
            GetAlignment(block.Align ?? "center"));
    }

    private static void WriteBarcode(Stream stream, string content, string? barcodeType, int width)
    {
        var normalized = content.Trim().ToUpperInvariant();
        if (normalized.Length == 0)
        {
            return;
        }

        var type = barcodeType?.Trim().ToLowerInvariant() switch
        {
            "code39" => (byte)0x45,
            _ => (byte)0x45
        };

        var data = Encoding.ASCII.GetBytes(normalized);
        var barcodeWidth = Math.Clamp(width, 2, 6);
        var height = barcodeWidth >= 4 ? 24 : 40;
        Write(stream, 0x1D, 0x48, 0x00);
        Write(stream, 0x1D, 0x68, (byte)height);
        Write(stream, 0x1D, 0x77, (byte)barcodeWidth);
        Write(stream, 0x1D, 0x6B, type, (byte)data.Length);
        stream.Write(data, 0, data.Length);
        Write(stream, 0x0A);
    }

    private static void WriteText(Stream stream, Encoding encoding, string text)
    {
        var bytes = encoding.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void Write(Stream stream, params byte[] bytes)
    {
        stream.Write(bytes, 0, bytes.Length);
    }
}
