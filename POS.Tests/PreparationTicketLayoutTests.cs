using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using POS.Api.Controllers;
using POS.Api.Models;
using POS.Client.Data;
using POS.Client.Services;
using POS.Shared.Constants;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Tests;

public static partial class Program
{
    private static async Task TestPrepTicket01_UnifiedSalesDesignRoutingModifiersNotesAndUsbEthernetParity()
    {
        var bmp = CreateMinimal24BitBmp(32, 16);
        string logoDataUri = "data:image/png;base64," + Convert.ToBase64String(bmp);
        var createdUtc = new DateTime(2026, 11, 28, 4, 30, 15, DateTimeKind.Utc); // 2026-11-28 12:30:15 Manila

        // 1. Kitchen-only order
        var kitchenOnlyReceipt = new ReceiptDto
        {
            OrderId = 901,
            OrderNumber = "POS01-000901",
            InvoiceNumber = "INV-000901",
            BranchName = "Sulitchon",
            ReceiptLogoDataUri = logoDataUri,
            TerminalName = "POS-01",
            CashierId = "YAFDAL",
            OrderType = "DINE-IN",
            TableNumber = "7",
            HeadCount = 4,
            CreatedAt = createdUtc,
            TotalAmount = 250m,
            Items = new()
            {
                new OrderItemResponseDto
                {
                    ProductId = 1,
                    ProductName = "LECHON OVERLOAD",
                    Quantity = 2m,
                    UnitPrice = 125m,
                    LineTotal = 250m,
                    IsKitchenItem = true,
                    IsBarItem = false,
                    SpecialInstructions = "Crispy skin, Extra hot sauce",
                    Modifiers = new()
                    {
                        new OrderItemModifierResponseDto { ModifierName = "Atchara", Quantity = 2 },
                        new OrderItemModifierResponseDto { ModifierName = "Extra Rice", Quantity = 1 }
                    }
                }
            }
        };

        var kOnlyTickets = PreparationTicketRouter.GenerateTickets(kitchenOnlyReceipt, "Kitchen-XP80", "Bar-XP80");
        Assert(kOnlyTickets.Count == 1 && kOnlyTickets[0].Station == "KITCHEN",
            "Kitchen-only order must generate ONLY a KITCHEN preparation ticket.");

        // Verify short order fits on single 48-col Font A row with Date on 80mm
        var kOnlyLines80 = DecodeEscPosLines(EscPosReceiptBuilder.BuildPreparationTicket(kOnlyTickets[0], CreateReceiptTestPrinterConfig(80)));
        AssertRightAlignedPair(kOnlyLines80, 48, "Order: POS01-000901", "Date: 2026-11-28 12:30:15");

        // 2. Bar-only order
        var barOnlyReceipt = new ReceiptDto
        {
            OrderId = 902,
            OrderNumber = "POS01-000902",
            InvoiceNumber = "INV-000902",
            BranchName = "Sulitchon",
            ReceiptLogoDataUri = logoDataUri,
            TerminalName = "POS-01",
            CashierId = "YAFDAL",
            OrderType = "TAKE-OUT",
            CreatedAt = createdUtc,
            TotalAmount = 180m,
            Items = new()
            {
                new OrderItemResponseDto
                {
                    ProductId = 2,
                    ProductName = "Calamansi Cooler Pitcher",
                    Quantity = 3m,
                    UnitPrice = 60m,
                    LineTotal = 180m,
                    IsKitchenItem = false,
                    IsBarItem = true,
                    SpecialInstructions = "Less ice, Separate sugar syrup",
                    Modifiers = new()
                    {
                        new OrderItemModifierResponseDto { ModifierName = "Mint Leaves", Quantity = 2 }
                    }
                }
            }
        };

        var bOnlyTickets = PreparationTicketRouter.GenerateTickets(barOnlyReceipt, "Kitchen-XP80", "Bar-XP80");
        Assert(bOnlyTickets.Count == 1 && bOnlyTickets[0].Station == "BAR",
            "Bar-only order must generate ONLY a BAR preparation ticket.");

        // 3. Combined order (Kitchen-only + Bar-only + Both + Retail, long names, fractional & multi quantities)
        var mixedReceipt = new ReceiptDto
        {
            OrderId = 903,
            OrderNumber = "POS01-20261128-000903",
            InvoiceNumber = "INV-000903",
            BranchName = "Sulitchon",
            ReceiptLogoDataUri = logoDataUri,
            TerminalName = "POS-01",
            CashierId = "YAFDAL",
            OrderType = "DINE-IN",
            TableNumber = "12",
            HeadCount = 6,
            CreatedAt = createdUtc,
            TotalAmount = 1850m,
            Items = new()
            {
                new OrderItemResponseDto
                {
                    ProductId = 10,
                    ProductName = "Artisanal Slow-Roasted Crispy Cebu Lechon Belly Heritage Family Platter",
                    Quantity = 0.75m,
                    UnitPrice = 950m,
                    LineTotal = 712.50m,
                    IsKitchenItem = true,
                    IsBarItem = false,
                    SpecialInstructions = "Chop into bite-sized pieces, No garlic on top, Serve immediately",
                    Modifiers = new()
                    {
                        new OrderItemModifierResponseDto { ModifierName = "Sarsa Cup", Quantity = 3 },
                        new OrderItemModifierResponseDto { ModifierName = "Spiced Vinegar", Quantity = 2 }
                    }
                },
                new OrderItemResponseDto
                {
                    ProductId = 11,
                    ProductName = "House Special Fresh Mango Graham Shake Grande",
                    Quantity = 4m,
                    UnitPrice = 120m,
                    LineTotal = 480m,
                    IsKitchenItem = false,
                    IsBarItem = true,
                    SpecialInstructions = "50% sweetness, Extra graham crumbs on side",
                    Modifiers = new()
                    {
                        new OrderItemModifierResponseDto { ModifierName = "Pearl Sinkers", Quantity = 2 },
                        new OrderItemModifierResponseDto { ModifierName = "Whipped Cream", Quantity = 1 }
                    }
                },
                new OrderItemResponseDto
                {
                    ProductId = 12,
                    ProductName = "Lechon Sisig & Beer Bucket Combo",
                    Quantity = 1m,
                    UnitPrice = 550m,
                    LineTotal = 550m,
                    IsKitchenItem = true,
                    IsBarItem = true,
                    SpecialInstructions = "Extra calamansi",
                    Modifiers = new()
                    {
                        new OrderItemModifierResponseDto { ModifierName = "Chili Flakes", Quantity = 1 }
                    }
                },
                new OrderItemResponseDto
                {
                    ProductId = 13,
                    ProductName = "Takeout Thermal Eco Bag",
                    Quantity = 1m,
                    UnitPrice = 107.50m,
                    LineTotal = 107.50m,
                    IsKitchenItem = false,
                    IsBarItem = false
                }
            }
        };

        // Sales Receipt must STILL keep logo and store name untouched
        string salesHtml = ReceiptHtmlFormatter.Format(mixedReceipt);
        Assert(salesHtml.Contains("ACKNOWLEDGEMENT RECEIPT", StringComparison.Ordinal) &&
               salesHtml.Contains("<h1>Sulitchon</h1>", StringComparison.Ordinal) &&
               salesHtml.Contains("<img class=\"receipt-logo\"", StringComparison.Ordinal) &&
               salesHtml.Contains("Php1,850.00", StringComparison.Ordinal),
            "Sales Receipt must remain completely unchanged with logo and store name intact.");

        var mixedTickets = PreparationTicketRouter.GenerateTickets(mixedReceipt, "Kitchen-XP80", "Bar-XP80");
        Assert(mixedTickets.Count == 2, $"Mixed order must generate 2 station tickets; got {mixedTickets.Count}.");

        var kitchen = mixedTickets.Single(t => t.Station == "KITCHEN");
        var bar = mixedTickets.Single(t => t.Station == "BAR");

        // Routing preservation
        Assert(kitchen.Items.Count == 2 &&
               kitchen.Items.Any(i => i.ProductId == 10) &&
               kitchen.Items.Any(i => i.ProductId == 12) &&
               !kitchen.Items.Any(i => i.ProductId == 11 || i.ProductId == 13),
            "Kitchen routing must contain only Kitchen + Combined items.");
        Assert(bar.Items.Count == 2 &&
               bar.Items.Any(i => i.ProductId == 11) &&
               bar.Items.Any(i => i.ProductId == 12) &&
               !bar.Items.Any(i => i.ProductId == 10 || i.ProductId == 13),
            "Bar routing must contain only Bar + Combined items.");
        Assert(kitchen.CashierId == "YAFDAL" && bar.CashierId == "YAFDAL",
            "Underlying CashierId must remain preserved on DTOs.");

        // Validate BOTH Kitchen and Bar across HTML, 80mm Font A ESC/POS, and 58mm Font A ESC/POS
        var cfg80 = CreateReceiptTestPrinterConfig(80);
        var cfg58 = CreateReceiptTestPrinterConfig(58);

        foreach (var ticket in new[] { kitchen, bar })
        {
            string html = PreparationTicketHtmlFormatter.Format(ticket);
            byte[] raw80 = EscPosReceiptBuilder.BuildPreparationTicket(ticket, cfg80);
            byte[] raw58 = EscPosReceiptBuilder.BuildPreparationTicket(ticket, cfg58);
            var lines80 = DecodeEscPosLines(raw80);
            var lines58 = DecodeEscPosLines(raw58);
            string esc80 = string.Join("\n", lines80);
            string esc58 = string.Join("\n", lines58);

            // Logo and store name completely removed from Kitchen & Bar receipts
            Assert(!html.Contains("receipt-logo", StringComparison.OrdinalIgnoreCase) &&
                   !html.Contains("<img", StringComparison.OrdinalIgnoreCase) &&
                   !html.Contains("Sulitchon", StringComparison.OrdinalIgnoreCase) &&
                   !esc80.Contains("Sulitchon", StringComparison.OrdinalIgnoreCase) &&
                   !esc58.Contains("Sulitchon", StringComparison.OrdinalIgnoreCase) &&
                   raw80.AsSpan().IndexOf(new byte[] { 0x1D, 0x76, 0x30 }) < 0 &&
                   raw58.AsSpan().IndexOf(new byte[] { 0x1D, 0x76, 0x30 }) < 0,
                $"{ticket.Station} receipt must completely omit store logo and store name.");

            // Compact top margin + enlarged readable typography for working distance
            Assert(html.Contains("padding: 0.5mm 0.5mm 0 0.5mm;", StringComparison.Ordinal) &&
                   html.Contains("font-size: 10px;", StringComparison.Ordinal) &&
                   html.Contains("font-size: 12.5px;", StringComparison.Ordinal) &&
                   html.Contains("font-size: 11px;", StringComparison.Ordinal) &&
                   html.Contains("font-size: 11.5px;", StringComparison.Ordinal),
                $"{ticket.Station} HTML must keep compact 0.5mm top margin and enlarged readable font hierarchy.");

            // Order (left) and Date (right) side-by-side in two columns
            Assert(html.Contains("<div class=\"meta-split\"><span class=\"meta-left\"><span class=\"meta-label\">Order:</span> POS01-20261128-000903</span><span class=\"meta-right\"><span class=\"meta-label\">Date:</span> 2026-11-28 12:30:15</span></div>", StringComparison.Ordinal),
                $"{ticket.Station} HTML must render Order (left) and Date (right) in .meta-split.");
            Assert(esc80.Contains("Order: POS01-20261128-000903", StringComparison.Ordinal) &&
                   esc80.Contains("Date: 2026-11-28 12:30:15", StringComparison.Ordinal) &&
                   esc58.Contains("Order: POS01-20261128-000903", StringComparison.Ordinal) &&
                   esc58.Contains("Date: 2026-11-28 12:30:15", StringComparison.Ordinal),
                $"{ticket.Station} ESC/POS must preserve Order and Date without clipping.");

            // No Cashier/Server/Invoice/Terminal displayed
            foreach (var forbidden in new[] { "Cashier:", "Server:", "YAFDAL", "Invoice #:", "INV-000903", "Terminal:", "POS-01" })
            {
                Assert(!html.Contains(forbidden, StringComparison.OrdinalIgnoreCase) &&
                       !esc80.Contains(forbidden, StringComparison.OrdinalIgnoreCase) &&
                       !esc58.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                    $"{ticket.Station} ticket must NOT display '{forbidden}'.");
            }

            // Operational info preserved: station title, table/guests/mode callout
            Assert(html.Contains($"*** {ticket.Station} ORDER ***", StringComparison.Ordinal) &&
                   html.Contains("TABLE: 12 (6 Guests) · DINE-IN", StringComparison.Ordinal) &&
                   esc80.Contains($"*** {ticket.Station} ORDER ***", StringComparison.Ordinal) &&
                   esc80.Contains("TABLE: 12 (6 Guests) | DINE-IN", StringComparison.Ordinal),
                $"{ticket.Station} ticket must preserve station header, table, headcount, and order type.");

            // ESC/POS uses readable Font A (1B 4D 00) for body + DoubleHeight header on 80mm, respecting paper width bounds
            Assert(raw80.AsSpan().IndexOf(EscPosCommands.FontA) >= 0 &&
                   raw58.AsSpan().IndexOf(EscPosCommands.FontA) >= 0 &&
                   raw80.AsSpan().IndexOf(EscPosCommands.SizeDoubleHeight) >= 0,
                $"{ticket.Station} ESC/POS must emit Font A (12x24) for readable body and DoubleHeight title on 80mm.");
            Assert(lines80.All(l => l.Length <= 48),
                $"{ticket.Station} 80mm Font A lines must be <= 48 cols; max={lines80.Max(l => l.Length)}.");
            Assert(lines58.All(l => l.Length <= 32),
                $"{ticket.Station} 58mm Font A lines must be <= 32 cols; max={lines58.Max(l => l.Length)}.");
        }

        // Verify Kitchen specific 3-column (Qty | Item | Details), wrapped long item name, Qty-aligned modifiers & special instructions
        string kHtml = PreparationTicketHtmlFormatter.Format(kitchen);
        var kLines80 = DecodeEscPosLines(EscPosReceiptBuilder.BuildPreparationTicket(kitchen, cfg80));
        string kEsc80 = string.Join("\n", kLines80);
        Assert(kHtml.Contains("<th class=\"col-qty\">Qty</th><th class=\"col-item\">Item</th><th class=\"col-details\">Details</th>", StringComparison.Ordinal) &&
               kHtml.Contains("<td class=\"col-qty\">1</td><td class=\"col-item\">Artisanal Slow-Roasted Crispy Cebu Lechon Belly Heritage Family Platter</td><td class=\"col-details\">0.75kg</td>", StringComparison.Ordinal) &&
               kHtml.Contains("<td class=\"col-qty\">1</td><td class=\"col-item\">Lechon Sisig &amp; Beer Bucket Combo</td><td class=\"col-details\">Php550.00</td>", StringComparison.Ordinal) &&
               !kHtml.Contains("Total Weight", StringComparison.OrdinalIgnoreCase) &&
               kHtml.Contains("<td class=\"col-qty mod-qty\">3</td><td class=\"col-item modifier-line\">+ Sarsa Cup</td>", StringComparison.Ordinal) &&
               kHtml.Contains("<td class=\"col-qty mod-qty\">2</td><td class=\"col-item modifier-line\">+ Spiced Vinegar</td>", StringComparison.Ordinal) &&
               kHtml.Contains("- Chop into bite-sized pieces", StringComparison.Ordinal) &&
               kHtml.Contains("- No garlic on top", StringComparison.Ordinal) &&
               kHtml.Contains("- Serve immediately", StringComparison.Ordinal) &&
               kLines80.Contains("Qty   Item                               Details") &&
               kLines80.Any(l => l.StartsWith("1     Artisanal Slow-Roasted Crispy", StringComparison.Ordinal) && l.EndsWith("0.75kg", StringComparison.Ordinal) && l.Length == 48) &&
               kLines80.Any(l => l.StartsWith("      Cebu Lechon Belly Heritage", StringComparison.Ordinal)) &&
               kLines80.Contains("1     Lechon Sisig & Beer Bucket       Php550.00") &&
               !kEsc80.Contains("Total Weight", StringComparison.OrdinalIgnoreCase) &&
               kLines80.Contains("3     + Sarsa Cup") &&
               kLines80.Contains("2     + Spiced Vinegar") &&
               kLines80.Contains("      - Chop into bite-sized pieces"),
            "Kitchen ticket must render 3-column Qty | Item | Details with Qty-aligned modifiers and notes.");

        // Verify Bar specific 2-column (Qty | Item) with Qty-aligned modifiers & special instructions
        string bHtml = PreparationTicketHtmlFormatter.Format(bar);
        var bLines80 = DecodeEscPosLines(EscPosReceiptBuilder.BuildPreparationTicket(bar, cfg80));
        string bEsc80 = string.Join(" ", bLines80.Select(l => l.Trim()));
        Assert(!bHtml.Contains("Details", StringComparison.Ordinal) &&
               bHtml.Contains("<th class=\"col-qty\">Qty</th><th class=\"col-item\">Item</th>", StringComparison.Ordinal) &&
               bHtml.Contains("<td class=\"col-qty\">4x</td>", StringComparison.Ordinal) &&
               bHtml.Contains("House Special Fresh Mango Graham Shake Grande", StringComparison.Ordinal) &&
               bHtml.Contains("<td class=\"col-qty mod-qty\">2x</td><td class=\"col-item modifier-line\">+ Pearl Sinkers</td>", StringComparison.Ordinal) &&
               bHtml.Contains("<td class=\"col-qty mod-qty\">1x</td><td class=\"col-item modifier-line\">+ Whipped Cream</td>", StringComparison.Ordinal) &&
               bHtml.Contains("- 50% sweetness", StringComparison.Ordinal) &&
               bHtml.Contains("- Extra graham crumbs on side", StringComparison.Ordinal) &&
               bLines80.Any(l => l.StartsWith("4x    House Special Fresh Mango Graham", StringComparison.Ordinal)) &&
               bLines80.Contains("2x    + Pearl Sinkers") &&
               bLines80.Contains("1x    + Whipped Cream") &&
               bLines80.Contains("      - 50% sweetness"),
            "Bar ticket must align item and modifier quantities in the Qty column and render notes cleanly.");

        // Verify USB and Ethernet byte-identical payload parity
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

            var ethRes = await svc.PrintPreparationTicketAsync(kitchen);
            Assert(ethRes.Success, $"Ethernet prep ticket print failed: {ethRes.Message}");
            await WaitForPayloadsAsync(netPrinter, 1);

            var cfg = await svc.GetConfigAsync(1);
            cfg.ConnectionType = PrinterConnectionModes.Usb;
            await svc.SaveConfigAsync(cfg);

            var usbRes = await svc.PrintPreparationTicketAsync(kitchen);
            Assert(usbRes.Success && usbTransport.SentPayloads.Count == 1, $"USB prep ticket print failed: {usbRes.Message}");
            Assert(netPrinter.LastPayload!.SequenceEqual(usbTransport.SentPayloads[0]),
                "Ethernet and USB Xprinter payloads for Preparation Ticket must be byte-identical.");
        }
        finally
        {
            localDb.Dispose();
            AppContext.SetData("POS.LocalDatabasePath", prevPath);
            try { File.Delete(tempDb); } catch { }
        }
    }

    private static async Task TestPrepTicket02_WeightByAmountVsByWeightMatrixAndEndToEndPipeline()
    {
        var cfg80 = CreateReceiptTestPrinterConfig(80);
        var cfg58 = CreateReceiptTestPrinterConfig(58);
        var createdUtc = new DateTime(2026, 11, 28, 3, 15, 0, DateTimeKind.Utc);

        // 1. Exact 3-column verification matrix: By Amount (Php50.00, Php500.00, Php1,000.00), By Weight (0.5kg, 1kg, 2kg, 5kg), and Fixed Chicken (2 | Chicken | Php250.00)
        var matrixCases = new (string Name, decimal Quantity, string PricingMethod, decimal? TargetAmount, decimal LineTotal, string ExpectedQty, string ExpectedDetails, string[] ForbiddenTokens)[]
        {
            ("Lechon", Math.Round(50m / 950m, 6), PricingMethods.WeightBased, 50m, 50.00m, "1", "Php50.00", new[] { "kg", "0.053" }),
            ("Lechon", Math.Round(500m / 950m, 6), PricingMethods.WeightBased, 500m, 500.00m, "1", "Php500.00", new[] { "kg", "0.526" }),
            ("Lechon", Math.Round(1000m / 950m, 6), PricingMethods.WeightBased, 1000m, 1000.00m, "1", "Php1,000.00", new[] { "kg", "1.053" }),
            ("Lechon", 0.5m, PricingMethods.WeightBased, null, 475.00m, "1", "0.5kg", new[] { "Php", "0.5 kg" }),
            ("Lechon", 1.00m, PricingMethods.WeightBased, null, 950.00m, "1", "1kg", new[] { "Php", "1.00", "1 kg" }),
            ("Lechon", 2.00m, PricingMethods.WeightBased, null, 1900.00m, "1", "2kg", new[] { "Php", "2.00", "2 kg" }),
            ("Lechon", 1.25m, PricingMethods.WeightBased, null, 1187.50m, "1", "1.25kg", new[] { "Php", "1.25 kg" }),
            ("Lechon", 5.00m, PricingMethods.WeightBased, null, 4750.00m, "1", "5kg", new[] { "Php", "5.00", "5 kg" }),
            ("Chicken", 2m, PricingMethods.Fixed, null, 250.00m, "2", "Php250.00", new[] { "kg", "2x" })
        };

        foreach (var tc in matrixCases)
        {
            var singleReceipt = new ReceiptDto
            {
                OrderId = 950,
                OrderNumber = "POS01-000950",
                InvoiceNumber = "INV-000950",
                BranchName = "Sulitchon",
                TerminalName = "POS-01",
                CashierId = "YAFDAL",
                OrderType = "DINE-IN",
                CreatedAt = createdUtc,
                TotalAmount = tc.LineTotal,
                Items = new()
                {
                    new OrderItemResponseDto
                    {
                        ProductId = 20,
                        ProductName = tc.Name,
                        Quantity = tc.Quantity,
                        BasePrice = tc.PricingMethod == PricingMethods.WeightBased ? 950m : 125m,
                        UnitPrice = tc.PricingMethod == PricingMethods.WeightBased ? 950m : 125m,
                        LineTotal = tc.LineTotal,
                        PricingMethod = tc.PricingMethod,
                        UnitOfMeasure = tc.PricingMethod == PricingMethods.WeightBased ? "kg" : "pc",
                        TargetAmount = tc.TargetAmount,
                        IsKitchenItem = true
                    }
                }
            };

            var kTicket = PreparationTicketRouter.GenerateTickets(singleReceipt).Single(t => t.Station == "KITCHEN");
            string html = PreparationTicketHtmlFormatter.Format(kTicket);
            string htmlBody = html.Split("<tbody>", 2)[1];
            var lines80 = DecodeEscPosLines(EscPosReceiptBuilder.BuildPreparationTicket(kTicket, cfg80));
            var lines58 = DecodeEscPosLines(EscPosReceiptBuilder.BuildPreparationTicket(kTicket, cfg58));
            string esc80 = string.Join("\n", lines80);
            string esc58 = string.Join("\n", lines58);

            string expectedRow80 = tc.ExpectedQty.PadRight(5) + " " + tc.Name.PadRight(29) + " " + tc.ExpectedDetails.PadLeft(12);
            int detWidth58 = Math.Max(10, tc.ExpectedDetails.Length);
            int itemWidth58 = 32 - 3 - detWidth58 - 2;
            string expectedRow58 = tc.ExpectedQty.PadRight(3) + " " + tc.Name.PadRight(itemWidth58) + " " + tc.ExpectedDetails.PadLeft(detWidth58);

            Assert(lines80.Contains("Qty   Item                               Details") && lines80.Contains(expectedRow80),
                $"80mm ESC/POS must render exact 48-col 3-column row '{expectedRow80}'; got:\n{esc80}");
            Assert(lines58.Contains("Qty Item                 Details") && lines58.Contains(expectedRow58),
                $"58mm ESC/POS must render exact 32-col 3-column row '{expectedRow58}'; got:\n{esc58}");
            Assert(lines80.All(l => l.Length <= 48) && lines58.All(l => l.Length <= 32),
                "All 80mm and 58mm Kitchen ESC/POS lines must fit within column bounds.");

            Assert(html.Contains("<th class=\"col-qty\">Qty</th><th class=\"col-item\">Item</th><th class=\"col-details\">Details</th>", StringComparison.Ordinal) &&
                   htmlBody.Contains($"<td class=\"col-qty\">{tc.ExpectedQty}</td><td class=\"col-item\">{tc.Name}</td><td class=\"col-details\">{tc.ExpectedDetails}</td>", StringComparison.Ordinal),
                $"HTML Kitchen Receipt preview must render 3-column row '{tc.ExpectedQty} | {tc.Name} | {tc.ExpectedDetails}'.");

            foreach (var forbidden in tc.ForbiddenTokens)
            {
                Assert(!htmlBody.Contains(forbidden, StringComparison.OrdinalIgnoreCase) &&
                       !esc80.Contains(forbidden, StringComparison.OrdinalIgnoreCase) &&
                       !esc58.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                    $"Kitchen Receipt body for '{tc.ExpectedDetails}' must NOT contain '{forbidden}'.");
            }

            Assert(!html.Contains("Total Weight", StringComparison.OrdinalIgnoreCase) &&
                   !esc80.Contains("Total Weight", StringComparison.OrdinalIgnoreCase) &&
                   !esc58.Contains("Total Weight", StringComparison.OrdinalIgnoreCase),
                "Kitchen Receipt must completely omit any Total Weight summary.");
        }

        // 2. End-to-End Persistence: Cart -> Offline SQLite -> Restart Reload -> Offline Sync -> ReceiptService + Direct Online OrdersController
        using var scope = new TempLocalDbScope("prep_weight_e2e");
        var dayUtc = new DateTime(2026, 11, 14, 6, 0, 0, DateTimeKind.Utc);
        SetDeterministicManilaClock(dayUtc);

        try
        {
            var (conn, serverDb, priorShift) = await CreateTestEnvAsync();
            await using var cleanup = conn;

            priorShift.Status = "CLOSED";
            priorShift.OpenedAt = dayUtc.AddDays(-1);
            priorShift.ClosedAt = dayUtc.AddDays(-1).AddHours(8);

            serverDb.Categories.Add(new Category { CategoryId = 1, Name = "Main", IsActive = true });
            serverDb.Products.AddRange(
                new Product { ProductId = 20, CategoryId = 1, Name = "LECHON", ProductType = "Standard", PricingMethod = PricingMethods.WeightBased, UnitOfMeasure = "kg", Price = 950m, IsKitchenItem = true, IsActive = true },
                new Product { ProductId = 22, CategoryId = 1, Name = "Calamansi Cooler", ProductType = "Standard", PricingMethod = PricingMethods.Fixed, UnitOfMeasure = "pc", Price = 60m, IsBarItem = true, IsActive = true });

            serverDb.BranchInventories.AddRange(
                new BranchInventory { BranchId = 1, ProductId = 20, StockQuantity = 50, LastUpdated = dayUtc },
                new BranchInventory { BranchId = 1, ProductId = 22, StockQuantity = 50, LastUpdated = dayUtc });

            serverDb.InvoiceSequences.Add(new InvoiceSequence
            {
                TerminalId = 1,
                SeriesCode = "TXN1",
                Prefix = "TXN1-",
                StartingNumber = 1,
                EndingNumber = 10000,
                LastIssuedNumber = 0,
                PaddingLength = 7,
                IsActive = true
            });
            await serverDb.SaveChangesAsync();

            await SeedOfflineBaselineAsync(configureOpeningFund: true, openingFund: 1000m, lastInvoiceNumber: 0);
            using (var seedLocal = new LocalPosDbContext())
            {
                seedLocal.Products.AddRange(
                    new LocalProduct { ProductId = 20, CategoryId = 1, CategoryName = "Main", Name = "LECHON", Price = 950m, PricingMethod = PricingMethods.WeightBased, UnitOfMeasure = "kg", TaxName = "VATable", IsKitchenItem = true, IsActive = true },
                    new LocalProduct { ProductId = 22, CategoryId = 1, CategoryName = "Main", Name = "Calamansi Cooler", Price = 60m, PricingMethod = PricingMethods.Fixed, UnitOfMeasure = "pc", TaxName = "VATable", IsBarItem = true, IsActive = true });
                await seedLocal.SaveChangesAsync();
            }

            using var offlineHttp = new HttpClient(new InProcSyncHandler(_ => throw new HttpRequestException("Offline"))) { BaseAddress = new Uri("http://localhost/") };
            var session = CreateOfflineTestSession(CreateSyntheticJwt("cashier1", "Cashier"), "cashier1", "Cashier");

            var shift = await ShiftSession.OpenAsync(offlineHttp, new OpenShiftDto
            {
                BranchId = 1,
                TerminalId = 1,
                OpeningFloat = 1000m,
                ClientShiftId = "shift-prep-weight-e2e"
            }, "cashier1", offline: true);

            using var cart = new CartService(session);
            var lechonDto = new ProductDto { ProductId = 20, CategoryId = 1, Name = "LECHON", Price = 950m, PricingMethod = PricingMethods.WeightBased, UnitOfMeasure = "kg", TaxName = "VATable", IsKitchenItem = true, IsActive = true };
            var drinkDto = new ProductDto { ProductId = 22, CategoryId = 1, Name = "Calamansi Cooler", Price = 60m, PricingMethod = PricingMethods.Fixed, UnitOfMeasure = "pc", TaxName = "VATable", IsBarItem = true, IsActive = true };

            // Add 1 By-Amount line (Php500) + 1 By-Weight line (1.25 kg = Php1,187.50) + 1 Bar drink (3x = Php180)
            cart.AddWeightBasedItem(lechonDto, weight: Math.Round(500m / 950m, 6), targetAmount: 500m);
            cart.AddWeightBasedItem(lechonDto, weight: 1.25m, targetAmount: null);
            cart.AddItem(drinkDto, quantity: 3);

            Assert(cart.Subtotal == 1867.50m, $"Cart subtotal must stay exact at 1867.50, got {cart.Subtotal}.");

            var createDto = new OrderCreateDto
            {
                ShiftId = shift.ShiftId,
                ClientShiftId = shift.ClientShiftId,
                BranchId = 1,
                OutletId = 1,
                TerminalId = 1,
                CashierId = "cashier1",
                OrderType = "DINE-IN",
                TableNumber = "4",
                HeadCount = 3,
                Items = cart.Items.Select(ci => new OrderItemCreateDto
                {
                    ProductId = ci.ProductId,
                    ProductName = ci.ProductName,
                    Quantity = ci.Quantity,
                    BasePrice = ci.BasePrice,
                    PricingMethod = ci.PricingMethod,
                    UnitOfMeasure = ci.UnitOfMeasure,
                    TargetAmount = ci.TargetAmount,
                    IsKitchenItem = ci.IsKitchenItem,
                    IsBarItem = ci.IsBarItem,
                    TaxName = ci.TaxName ?? "VATable"
                }).ToList()
            };

            OfflineCheckoutResultDto offlineSale;
            using (var coDb = new LocalPosDbContext())
            {
                offlineSale = await new OfflineCheckoutService(coDb, session).ProcessSaleAsync(createDto, 2000m, "CASH", null, "cashier1");
            }
            Assert(offlineSale.Success && offlineSale.Receipt != null, $"Offline checkout must succeed: {offlineSale.ErrorMessage}");

            ReceiptDto? reloadedOfflineReceipt;
            using (var reloadDb = new LocalPosDbContext())
            {
                reloadedOfflineReceipt = await OfflineCheckoutService.LoadSavedReceiptFromDbAsync(reloadDb, offlineSale.LocalTransactionId!, session);
            }
            Assert(reloadedOfflineReceipt != null, "Reloaded SQLite receipt must exist.");

            // Sync offline sale to server & load via ReceiptService
            var syncCtrl = CreateTerminalSyncController(serverDb);
            var cashCtrl = CreateController(serverDb, "POS-1", "Terminal");
            using var inProcHttp = new HttpClient(new InProcSyncHandler(async req =>
            {
                string path = req.RequestUri!.AbsolutePath;
                var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                if (path.EndsWith("api/cash-drawer/open-shift", StringComparison.OrdinalIgnoreCase))
                {
                    var dto = JsonSerializer.Deserialize<OpenShiftDto>(await req.Content!.ReadAsStringAsync(), jsonOpts)!;
                    return ObjectResultToHttpResponse(await cashCtrl.OpenShift(dto));
                }
                if (path.EndsWith("api/offline-sync/transactions", StringComparison.OrdinalIgnoreCase))
                {
                    var dto = JsonSerializer.Deserialize<OfflineTransactionSyncRequest>(await req.Content!.ReadAsStringAsync(), jsonOpts)!;
                    return ActionResultToHttpResponse(await syncCtrl.SyncTransaction(dto));
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            {
                BaseAddress = new Uri("http://localhost/")
            };
            inProcHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);

            using (var syncDb = new LocalPosDbContext())
            {
                var syncSvc = new OfflineTransactionSyncService(syncDb);
                var queue = await syncSvc.GetPendingOutboxItemsAsync();
                Assert(queue.Count == 2, $"Expected 2 outbox items, got {queue.Count}.");
                Assert(await syncSvc.UploadTransactionAsync(queue[0], inProcHttp), "SHIFT_OPEN sync failed.");
                Assert(await syncSvc.UploadTransactionAsync(queue[1], inProcHttp), "Offline Order sync failed.");
            }

            var syncedServerOrder = await serverDb.Orders.AsNoTracking().SingleAsync();
            var syncedOnlineReceipt = await new POS.Api.Services.ReceiptService(serverDb).GetReceiptAsync(syncedServerOrder.OrderId);
            Assert(syncedOnlineReceipt != null, "Synced server receipt must load via ReceiptService.");

            // Also verify direct Online OrdersController.CreateOrder -> ReceiptService
            var onlineServerShift = await serverDb.CashDrawerShifts.AsNoTracking().SingleAsync(s => s.Status == "OPEN");
            var ordersCtrl = new OrdersController(serverDb, new POS.Api.Services.SequenceService(serverDb), new POS.Api.Services.DiscountCalculationService())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = BuildPrincipal("cashier1", "Cashier", 1, 1) }
                }
            };
            createDto.ShiftId = onlineServerShift.ShiftId;
            var createAction = await ordersCtrl.CreateOrder(createDto);
            var okRes = createAction.Result as OkObjectResult;
            var createdOrderDto = okRes?.Value as OrderResponseDto;
            Assert(createdOrderDto != null && createdOrderDto.Items[0].TargetAmount == 500m && createdOrderDto.Items[1].TargetAmount == null,
                "Direct Online OrdersController must persist and return TargetAmount=500 for By Amount and null for By Weight.");

            serverDb.Payments.Add(new Payment
            {
                OrderId = createdOrderDto!.OrderId,
                PaymentMethod = "CASH",
                Amount = createdOrderDto.TotalAmount,
                AmountTendered = 2000m,
                ChangeAmount = 2000m - createdOrderDto.TotalAmount,
                PaymentStatus = PaymentStatuses.Paid,
                ProcessedBy = "cashier1",
                PaidAt = dayUtc
            });
            var trackedOnlineOrder = await serverDb.Orders.SingleAsync(o => o.OrderId == createdOrderDto.OrderId);
            trackedOnlineOrder.PaymentStatus = PaymentStatuses.Paid;
            trackedOnlineOrder.OrderStatus = "COMPLETED";
            await serverDb.SaveChangesAsync();

            var directOnlineReceipt = await new POS.Api.Services.ReceiptService(serverDb).GetReceiptAsync(createdOrderDto.OrderId);
            Assert(directOnlineReceipt != null, "Direct online receipt must load via ReceiptService.");

            // Verify ALL 4 receipts (immediate offline, SQLite reload, synced server, direct online API) produce identical Kitchen & Bar prep tickets
            foreach (var (stage, rcpt) in new[]
            {
                ("ImmediateOffline", offlineSale.Receipt!),
                ("ReloadedSQLite", reloadedOfflineReceipt!),
                ("SyncedServer", syncedOnlineReceipt!),
                ("DirectOnlineApi", directOnlineReceipt!)
            })
            {
                var tickets = PreparationTicketRouter.GenerateTickets(rcpt, "Kitchen-1", "Bar-1");
                var kTicket = tickets.Single(t => t.Station == "KITCHEN");
                var bTicket = tickets.Single(t => t.Station == "BAR");

                string kHtml = PreparationTicketHtmlFormatter.Format(kTicket);
                string kEsc80 = string.Join("\n", DecodeEscPosLines(EscPosReceiptBuilder.BuildPreparationTicket(kTicket, cfg80)));
                string bHtml = PreparationTicketHtmlFormatter.Format(bTicket);
                string bEsc80 = string.Join("\n", DecodeEscPosLines(EscPosReceiptBuilder.BuildPreparationTicket(bTicket, cfg80)));

                Assert(kHtml.Contains("<td class=\"col-qty\">1</td><td class=\"col-item\">LECHON</td><td class=\"col-details\">Php500.00</td>", StringComparison.Ordinal) &&
                       kHtml.Contains("<td class=\"col-qty\">1</td><td class=\"col-item\">LECHON</td><td class=\"col-details\">1.25kg</td>", StringComparison.Ordinal) &&
                       !kHtml.Contains("0.526", StringComparison.Ordinal) &&
                       !kHtml.Contains("Total Weight", StringComparison.OrdinalIgnoreCase) &&
                       kEsc80.Contains("1     LECHON                           Php500.00", StringComparison.Ordinal) &&
                       kEsc80.Contains("1     LECHON                              1.25kg", StringComparison.Ordinal) &&
                       !kEsc80.Contains("0.526", StringComparison.Ordinal) &&
                       !kEsc80.Contains("Total Weight", StringComparison.OrdinalIgnoreCase),
                    $"[{stage}] Kitchen Receipt HTML & ESC/POS must display 3-column '1 | LECHON | Php500.00' and '1 | LECHON | 1.25kg' with no Total Weight.");

                Assert(!bHtml.Contains("Details", StringComparison.Ordinal) &&
                       bHtml.Contains("<td class=\"col-qty\">3x</td><td class=\"col-item\">Calamansi Cooler</td>", StringComparison.Ordinal) &&
                       bEsc80.Contains("3x    Calamansi Cooler", StringComparison.Ordinal),
                    $"[{stage}] Bar Receipt must align '3x    Calamansi Cooler' in 2-column layout.");
            }
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }
}
