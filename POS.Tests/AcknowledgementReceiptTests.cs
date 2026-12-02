using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using POS.Client.Data;
using POS.Client.Services;
using POS.Shared.Constants;
using POS.Shared.Models;

namespace POS.Tests;

public static partial class Program
{
    private static Task TestAckReceipt01_ClientScenarioRemovedRetainedFieldsAndPaymentMatrix()
    {
        // Exact client verification scenario:
        // Order: POS01-000003, Date: 2026-11-27, Cashier: YASER,
        // Item: LECHON W RICE, Qty: 1, Price: Php100.00, Total: Php100.00,
        // Payment Type: CASH, Cash Tendered: Php500.00, Change: Php400.00
        var scenarioReceipt = new ReceiptDto
        {
            OrderId = 3,
            OrderNumber = "POS01-000003",
            InvoiceNumber = "INV-000003",
            BranchId = 1,
            BranchName = "Sulitchon",
            BranchCode = "BR-01",
            BranchAddress = "Sta. Rosa, Laguna",
            BranchPhone = "0917-000-0000",
            TerminalId = 1,
            TerminalName = "POS-01",
            CashierId = "YASER",
            OrderType = "DINE-IN",
            TableNumber = "4",
            HeadCount = 2,
            CreatedAt = new DateTime(2026, 11, 27, 6, 15, 0, DateTimeKind.Utc), // 2026-11-27 14:15:00 Manila
            PaidAt = new DateTime(2026, 11, 27, 6, 15, 0, DateTimeKind.Utc),
            VatDisplay = true,
            ShowCustomerDetailsOnReceipt = true,
            CustomerName = "Walk-in Customer",
            Subtotal = 100.00m,
            VatableSales = 89.29m,
            VatAmount = 10.71m,
            TotalAmount = 100.00m,
            Items = new()
            {
                new OrderItemResponseDto
                {
                    OrderItemId = 1,
                    ProductId = 101,
                    ProductName = "LECHON W RICE",
                    Quantity = 1m,
                    UnitPrice = 100.00m,
                    LineTotal = 100.00m,
                    PricingMethod = PricingMethods.Fixed
                }
            },
            Payments = new()
            {
                new PaymentResponseDto
                {
                    PaymentMethod = "CASH",
                    Amount = 100.00m,
                    AmountTendered = 500.00m,
                    ChangeAmount = 400.00m,
                    PaymentStatus = PaymentStatuses.Paid
                }
            }
        };

        var (html, esc58, esc80, lines58, lines80) = RenderAllFormats(scenarioReceipt);

        // 1. Title replaced cleanly + original container/body spacing preserved + header/footer-only reduction
        Assert(html.Contains("padding: 0.5mm 0.5mm 0 0.5mm;", StringComparison.Ordinal) &&
               html.Contains("margin-bottom: 1.1mm;", StringComparison.Ordinal) &&
               html.Contains("margin: 1.1mm 0;", StringComparison.Ordinal) &&
               html.Contains("margin: 0.55mm 0;", StringComparison.Ordinal) &&
               html.Contains("margin: 0.45mm 0;", StringComparison.Ordinal) &&
               html.Contains("margin: 0.65mm 0;", StringComparison.Ordinal) &&
               html.Contains("margin-bottom: 0.75mm;", StringComparison.Ordinal) &&
               html.Contains("margin-bottom: 0.5mm;", StringComparison.Ordinal) &&
               html.Contains("margin-top: 0.4mm;", StringComparison.Ordinal) &&
               html.Contains("height: 5mm;", StringComparison.Ordinal) &&
               html.Contains("max-width: 36mm;", StringComparison.Ordinal) &&
               html.Contains("max-height: 16mm;", StringComparison.Ordinal) &&
               html.Contains("object-fit: contain;", StringComparison.Ordinal),
            "HTML receipt must preserve container/body spacing while trimming header/footer spacing only.");
        Assert(html.Contains("<p class=\"doc-title\">ACKNOWLEDGEMENT RECEIPT</p>", StringComparison.Ordinal) &&
               esc80.Contains("ACKNOWLEDGEMENT RECEIPT", StringComparison.Ordinal) &&
               esc58.Contains("ACKNOWLEDGEMENT RECEIPT", StringComparison.Ordinal),
            "HTML, 80mm, and 58mm receipts must display 'ACKNOWLEDGEMENT RECEIPT'.");
        Assert(!html.Contains("SALES RECEIPT", StringComparison.OrdinalIgnoreCase) &&
               !esc80.Contains("SALES RECEIPT", StringComparison.OrdinalIgnoreCase) &&
               !esc58.Contains("SALES RECEIPT", StringComparison.OrdinalIgnoreCase),
            "Old 'SALES RECEIPT' title must be removed from all receipt outputs.");

        // 1b. Currency uses Php without space, never uppercase PHP
        Assert(!html.Contains("PHP", StringComparison.Ordinal) &&
               !esc80.Contains("PHP", StringComparison.Ordinal) &&
               !esc58.Contains("PHP", StringComparison.Ordinal) &&
               !html.Contains("Php ", StringComparison.Ordinal) &&
               !esc80.Contains("Php ", StringComparison.Ordinal) &&
               !esc58.Contains("Php ", StringComparison.Ordinal),
            "Acknowledgement Receipt must use 'Php' immediately followed by the amount, never 'PHP' or 'Php '.");

        // 2. Removed fields absent (including Cashier display, while DTO CashierId remains intact)
        Assert(scenarioReceipt.CashierId == "YASER", "ReceiptDto.CashierId must remain preserved on transaction data.");
        foreach (var forbidden in new[]
        {
            "Invoice:", "INV-000003", "Type:", "DINE-IN", "Terminal:", "POS-01",
            "Cashier:", "YASER",
            "NOT A BIR TAX INVOICE", "For transaction reference only",
            ReceiptCompanyInfo.CompanyName, ReceiptCompanyInfo.Email, ReceiptCompanyInfo.Address,
            "Vatable Sales", "VAT (12%)", "[CUSTOMER INFORMATION]", "Walk-in Customer"
        })
        {
            Assert(!html.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                $"HTML acknowledgement receipt must NOT contain '{forbidden}'.");
            Assert(!esc80.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                $"80mm ESC/POS acknowledgement receipt must NOT contain '{forbidden}'.");
            Assert(!esc58.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                $"58mm ESC/POS acknowledgement receipt must NOT contain '{forbidden}'.");
        }

        // 3. Retained Order (left) and Date (right) in a single two-column row
        Assert(html.Contains("<div class=\"meta-split\"><span class=\"meta-left\"><span class=\"meta-label\">Order:</span> POS01-000003</span><span class=\"meta-right\"><span class=\"meta-label\">Date:</span> 2026-11-27 14:15:00</span></div>", StringComparison.Ordinal),
            "HTML receipt must render Order (left) and Date (right) side-by-side in .meta-split.");
        AssertRightAlignedPair(lines80, 64, "Order: POS01-000003", "Date: 2026-11-27 14:15:00");
        Assert(esc58.Contains("Order: POS01-000003", StringComparison.Ordinal) &&
               esc58.Contains("Date: 2026-11-27 14:15:00", StringComparison.Ordinal),
            "58mm ESC/POS receipt must preserve Order and Date cleanly within 42 cols.");

        // 3b. Long order number stays single-row on 80mm Font B without overlap
        var longOrderReceipt = new ReceiptDto
        {
            OrderNumber = "POS01-20261127-000003",
            BranchName = "Sulitchon",
            CashierId = "YASER",
            CreatedAt = scenarioReceipt.CreatedAt,
            TotalAmount = 100.00m,
            Items = scenarioReceipt.Items,
            Payments = scenarioReceipt.Payments
        };
        var (htmlLongOrd, _, _, lines58LongOrd, lines80LongOrd) = RenderAllFormats(longOrderReceipt);
        Assert(htmlLongOrd.Contains("<span class=\"meta-left\"><span class=\"meta-label\">Order:</span> POS01-20261127-000003</span><span class=\"meta-right\"><span class=\"meta-label\">Date:</span> 2026-11-27 14:15:00</span>", StringComparison.Ordinal) &&
               !htmlLongOrd.Contains("Cashier:", StringComparison.OrdinalIgnoreCase),
            "Long order number HTML must keep Order/Date side-by-side and omit Cashier.");
        AssertRightAlignedPair(lines80LongOrd, 64, "Order: POS01-20261127-000003", "Date: 2026-11-27 14:15:00");
        Assert(lines58LongOrd.All(l => l.Length <= 42) && lines80LongOrd.All(l => l.Length <= 64),
            "Long order number receipt must stay within 58mm (42-col) and 80mm (64-col) widths.");

        // 4. 4-column Purchased Items layout (Item | Qty | Price | Amount) + ESC/POS Font B (1B 4D 01), untouched body line spacing, and trimmed footer cut feed
        byte[] raw80 = EscPosReceiptBuilder.BuildReceipt(scenarioReceipt, CreateReceiptTestPrinterConfig(80));
        byte[] raw58 = EscPosReceiptBuilder.BuildReceipt(scenarioReceipt, CreateReceiptTestPrinterConfig(58));
        var noCutCfg80 = CreateReceiptTestPrinterConfig(80);
        noCutCfg80.AutoCutEnabled = false;
        byte[] raw80NoCut = EscPosReceiptBuilder.BuildReceipt(scenarioReceipt, noCutCfg80);
        Assert(raw80.AsSpan().IndexOf(EscPosCommands.FontB) >= 0 && raw58.AsSpan().IndexOf(EscPosCommands.FontB) >= 0,
            "Both 80mm and 58mm ESC/POS receipts must emit ESC M 1 (Font B) for compact readable thermal text.");
        Assert(raw80.AsSpan().IndexOf(new byte[] { 0x1B, 0x33 }) < 0,
            "ESC/POS receipt must preserve default body line spacing without emitting ESC 3 n.");
        Assert(raw80.AsSpan().EndsWith(new byte[] { 0x1B, 0x64, 0x01, 0x1D, 0x56, 0x42, 0x00 }),
            "ESC/POS auto-cut receipt must trim footer feed to 1 line before GS V 66 0 cut.");
        Assert(raw80NoCut.AsSpan().EndsWith(new byte[] { 0x1B, 0x64, 0x02 }),
            "ESC/POS non-cut receipt must trim footer feed to 2 lines.");
        Assert(html.Contains("<th class=\"col-item\">Item</th><th class=\"col-qty\">Qty</th><th class=\"col-price\">Price</th><th class=\"col-amount\">Amount</th>", StringComparison.Ordinal) &&
               html.Contains("<td class=\"col-item\">LECHON W RICE</td><td class=\"col-qty\">1</td><td class=\"col-price\">Php100.00</td><td class=\"col-amount\">Php100.00</td>", StringComparison.Ordinal),
            "HTML receipt must render 4-column table with LECHON W RICE | 1 | Php100.00 | Php100.00.");
        Assert(lines80.Contains("Item                             Qty         Price        Amount") &&
               lines80.Contains("LECHON W RICE                      1     Php100.00     Php100.00"),
            "80mm Font B ESC/POS must render exact 64-column header and single-line LECHON W RICE row.");
        Assert(lines58.All(l => l.Length <= 42) && lines80.All(l => l.Length <= 64),
            "All 58mm Font B lines must be <= 42 cols and all 80mm Font B lines must be <= 64 cols.");

        // 5. Transaction summary values: Total=100 (Font A), Payment CASH=500 (Font B), Change=400, Total Items=1
        Assert(html.Contains("<div class=\"row total\"><span class=\"label\">TOTAL</span><span class=\"amount\">Php100.00</span></div>", StringComparison.Ordinal),
            "HTML TOTAL row must display Php100.00.");
        AssertHtmlRow(html, "Payment: CASH", "Php500.00");
        AssertHtmlRow(html, "Change", "Php400.00");
        AssertHtmlRow(html, "Total Items", "1");

        AssertRightAlignedPair(lines80, 48, "TOTAL", "Php100.00");
        AssertRightAlignedPair(lines80, 64, "Payment: CASH", "Php500.00");
        AssertRightAlignedPair(lines80, 64, "Change", "Php400.00");
        AssertRightAlignedPair(lines80, 64, "Total Items", "1");

        AssertRightAlignedPair(lines58, 32, "TOTAL", "Php100.00");
        AssertRightAlignedPair(lines58, 42, "Payment: CASH", "Php500.00");
        AssertRightAlignedPair(lines58, 42, "Change", "Php400.00");
        AssertRightAlignedPair(lines58, 42, "Total Items", "1");

        // 6. Footer contains ONLY "Thank you for your purchase!"
        Assert(html.Contains("<div class=\"footer\"><p>Thank you for your purchase!</p></div>", StringComparison.Ordinal) &&
               esc80.Contains("Thank you for your purchase!", StringComparison.Ordinal) &&
               esc58.Contains("Thank you for your purchase!", StringComparison.Ordinal),
            "Footer must contain only 'Thank you for your purchase!'.");

        // 7. Exact cash payment (no change)
        var exactCash = new ReceiptDto
        {
            OrderNumber = "POS01-000004",
            BranchName = "Sulitchon",
            CashierId = "YASER",
            CreatedAt = scenarioReceipt.CreatedAt,
            TotalAmount = 100.00m,
            Items = scenarioReceipt.Items,
            Payments = new()
            {
                new PaymentResponseDto { PaymentMethod = "CASH", Amount = 100.00m, AmountTendered = 100.00m, ChangeAmount = 0m, PaymentStatus = PaymentStatuses.Paid }
            }
        };
        var (htmlExact, _, _, lines58Exact, lines80Exact) = RenderAllFormats(exactCash);
        AssertHtmlRow(htmlExact, "Payment: CASH", "Php100.00");
        AssertHtmlRow(htmlExact, "Change", "Php0.00");
        AssertRightAlignedPair(lines80Exact, 64, "Payment: CASH", "Php100.00");
        AssertRightAlignedPair(lines80Exact, 64, "Change", "Php0.00");
        AssertRightAlignedPair(lines58Exact, 42, "Change", "Php0.00");

        // 8. Non-cash payment + large amounts verification (Php100.00, Php500.00, Php1,250.00, Php10,000.00)
        var largeAmountsReceipt = new ReceiptDto
        {
            OrderNumber = "POS01-000005",
            BranchName = "Sulitchon",
            CashierId = "YASER",
            CreatedAt = scenarioReceipt.CreatedAt,
            TotalAmount = 10000.00m,
            Items = new()
            {
                new OrderItemResponseDto { ProductName = "WHOLE LECHON", Quantity = 8m, UnitPrice = 1250.00m, LineTotal = 10000.00m }
            },
            Payments = new()
            {
                new PaymentResponseDto { PaymentMethod = "GCASH", Amount = 10000.00m, AmountTendered = 10000.00m, ChangeAmount = 0m, ReferenceNumber = "GC-20261127-88", PaymentStatus = PaymentStatuses.Paid }
            }
        };
        var (htmlLarge, esc58Large, esc80Large, lines58Large, lines80Large) = RenderAllFormats(largeAmountsReceipt);
        Assert(htmlLarge.Contains("<td class=\"col-item\">WHOLE LECHON</td><td class=\"col-qty\">8</td><td class=\"col-price\">Php1,250.00</td><td class=\"col-amount\">Php10,000.00</td>", StringComparison.Ordinal),
            "HTML must format Php1,250.00 and Php10,000.00 with thousand separators and zero space after Php.");
        AssertHtmlRow(htmlLarge, "Payment: GCASH", "Php10,000.00");
        AssertHtmlRow(htmlLarge, "Change", "Php0.00");
        AssertHtmlRow(htmlLarge, "Total Items", "8");
        Assert(htmlLarge.Contains("Reference: GC-20261127-88", StringComparison.Ordinal) &&
               esc80Large.Contains("Reference: GC-20261127-88", StringComparison.Ordinal) &&
               esc58Large.Contains("Reference: GC-20261127-88", StringComparison.Ordinal),
            "Non-cash receipt must preserve payment reference number.");
        Assert(lines80Large.Contains("WHOLE LECHON                       8   Php1,250.00  Php10,000.00"),
            "80mm Font B ESC/POS must align Php1,250.00 and Php10,000.00 cleanly on a single 64-col row.");
        AssertRightAlignedPair(lines80Large, 48, "TOTAL", "Php10,000.00");
        AssertRightAlignedPair(lines80Large, 64, "Payment: GCASH", "Php10,000.00");
        AssertRightAlignedPair(lines80Large, 64, "Total Items", "8");
        Assert(!htmlLarge.Contains("PHP", StringComparison.Ordinal) &&
               !esc80Large.Contains("PHP", StringComparison.Ordinal) &&
               !esc58Large.Contains("PHP", StringComparison.Ordinal),
            "Large-amount receipt must never contain uppercase PHP.");
        Assert(lines58Large.All(l => l.Length <= 42) && lines80Large.All(l => l.Length <= 64),
            "Large-amount receipt must respect 58mm/80mm Font B column bounds.");

        return Task.CompletedTask;
    }

    private static async Task TestAckReceipt02_MultipleItemsModifiersLongNamesAndUsbEthernetParity()
    {
        var complexReceipt = new ReceiptDto
        {
            OrderNumber = "POS01-000006",
            InvoiceNumber = "INV-000006",
            BranchName = "Sulitchon",
            BranchTagline = "Authentic Cebu Lechon",
            CashierId = "YASER",
            CreatedAt = new DateTime(2026, 11, 27, 7, 0, 0, DateTimeKind.Utc),
            TotalAmount = 1695.00m,
            Items = new()
            {
                new OrderItemResponseDto
                {
                    OrderItemId = 1,
                    ProductName = "LECHON W RICE",
                    Quantity = 2m,
                    UnitPrice = 100.00m,
                    LineTotal = 200.00m,
                    Modifiers = new()
                    {
                        new OrderItemModifierResponseDto { ModifierName = "Extra Rice", AdditionalPrice = 25.00m, Quantity = 2 },
                        new OrderItemModifierResponseDto { ModifierName = "Less Oil", AdditionalPrice = 0m, Quantity = 1 }
                    }
                },
                new OrderItemResponseDto
                {
                    OrderItemId = 2,
                    ProductName = "Artisanal Slow-Roasted Crispy Cebu Lechon Belly Family Heritage Platter",
                    Quantity = 1.578947m,
                    UnitPrice = 950.00m,
                    LineTotal = 1495.00m,
                    PricingMethod = PricingMethods.WeightBased,
                    UnitOfMeasure = "kg",
                    Modifiers = new()
                    {
                        new OrderItemModifierResponseDto { ModifierName = "Sarsa Cup", AdditionalPrice = 0m, Quantity = 2 }
                    }
                }
            },
            Payments = new()
            {
                new PaymentResponseDto
                {
                    PaymentMethod = "CASH",
                    Amount = 1695.00m,
                    AmountTendered = 2000.00m,
                    ChangeAmount = 305.00m,
                    PaymentStatus = PaymentStatuses.Paid
                }
            }
        };

        var (html, esc58, esc80, lines58, lines80) = RenderAllFormats(complexReceipt);

        Assert(lines58.All(l => l.Length <= 42), $"58mm Font B long-name/modifier receipt exceeded 42 cols: max={lines58.Max(l => l.Length)}.");
        Assert(lines80.All(l => l.Length <= 64), $"80mm Font B long-name/modifier receipt exceeded 64 cols: max={lines80.Max(l => l.Length)}.");

        Assert(html.Contains("<td class=\"col-item mod-name\">+ Extra Rice</td><td class=\"col-qty mod-qty\">2</td><td class=\"col-price mod-unit-price\">Php25.00</td><td class=\"col-amount mod-price\">(Php50.00)</td>", StringComparison.Ordinal) &&
               html.Contains("<td class=\"col-item mod-name\">+ Less Oil</td><td class=\"col-qty mod-qty\">1</td><td class=\"col-price mod-unit-price\"></td><td class=\"col-amount mod-price\"></td>", StringComparison.Ordinal) &&
               html.Contains("<td class=\"col-item mod-name\">+ Sarsa Cup</td><td class=\"col-qty mod-qty\">2</td><td class=\"col-price mod-unit-price\"></td><td class=\"col-amount mod-price\">(Free)</td>", StringComparison.Ordinal),
            "HTML must align modifier quantities in the Qty column and unit/subtotal prices with Php format.");
        int headerQtyEnd80 = lines80.First(l => l.StartsWith("Item ", StringComparison.Ordinal)).IndexOf("Qty", StringComparison.Ordinal) + 3;
        Assert(lines80.Contains("  + Extra Rice                     2      Php25.00    (Php50.00)") &&
               lines80.Contains("  + Less Oil                       1") &&
               lines80.Contains("  + Sarsa Cup                      2                      (Free)") &&
               lines80.Single(l => l.Contains("+ Extra Rice", StringComparison.Ordinal))[..headerQtyEnd80].EndsWith(" 2", StringComparison.Ordinal) &&
               esc80.Contains("1.579 kg", StringComparison.Ordinal) &&
               esc58.Contains("1.579 kg", StringComparison.Ordinal),
            "58mm and 80mm ESC/POS must align modifier quantities under Qty column and render weight quantities with Php format.");
        Assert(!html.Contains("PHP", StringComparison.Ordinal) &&
               !esc80.Contains("PHP", StringComparison.Ordinal) &&
               !esc58.Contains("PHP", StringComparison.Ordinal),
            "Complex receipt with modifiers must never emit uppercase PHP.");
        AssertHtmlRow(html, "Total Items", "3");
        AssertHtmlRow(html, "Total Weight", "1.579 kg");
        AssertRightAlignedPair(lines80, 64, "Payment: CASH", "Php2,000.00");
        AssertRightAlignedPair(lines80, 64, "Change", "Php305.00");
        AssertRightAlignedPair(lines80, 64, "Total Items", "3");

        // Verify USB and Ethernet Xprinter transports receive byte-identical ESC/POS Acknowledgement Receipt payloads
        await using var netPrinter = new LoopbackPrinterServer();
        using var netTransport = new EscPosTcpTransport();
        var usbTransport = new SimulatedUsbPrinterTransport();
        var (tempDb, prevPath, localDb, session) = CreateOfflineDrawerTestEnv("manager1", "Manager");
        try
        {
            var svc = CreateUnifiedService(netTransport, session, usbTransport);
            await svc.SaveConfigAsync(new LocalPrinterHardwareConfig
            {
                TerminalId = 1,
                PrinterEnabled = true,
                ConnectionType = PrinterConnectionModes.Ethernet,
                PrinterIpAddress = "127.0.0.1",
                PrinterPort = netPrinter.Port,
                UsbDeviceId = usbTransport.ActiveDeviceId,
                UsbDeviceName = usbTransport.DisplayName,
                PaperWidthMm = 80,
                AutoCutEnabled = true
            });

            var ethRes = await svc.PrintReceiptAsync(complexReceipt);
            Assert(ethRes.Success, $"Ethernet print failed: {ethRes.Message}");
            await WaitForPayloadsAsync(netPrinter, 1);

            var cfg = await svc.GetConfigAsync(1);
            cfg.ConnectionType = PrinterConnectionModes.Usb;
            await svc.SaveConfigAsync(cfg);

            var usbRes = await svc.PrintReceiptAsync(complexReceipt);
            Assert(usbRes.Success && usbTransport.SentPayloads.Count == 1, $"USB print failed: {usbRes.Message}");
            Assert(netPrinter.LastPayload!.SequenceEqual(usbTransport.SentPayloads[0]),
                "Ethernet and USB Xprinter payloads for Acknowledgement Receipt must be byte-identical.");
        }
        finally
        {
            localDb.Dispose();
            AppContext.SetData("POS.LocalDatabasePath", prevPath);
            try { File.Delete(tempDb); } catch { }
        }
    }
}
