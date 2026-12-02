using System;
using System.Globalization;
using System.Net;
using System.Text;
using POS.Shared.Models;

namespace POS.Client.Services;

/// <summary>
/// 80 mm thermal preparation ticket formatter for Kitchen and Bar stations.
/// Compact header (no logo or store name) with enlarged working-distance typography
/// for scannable quantities, items, modifiers, and preparation notes.
/// </summary>
public static class PreparationTicketHtmlFormatter
{
    public static string Format(PreparationTicketDto ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        var stationName = (ticket.Station ?? "KITCHEN").ToUpperInvariant();
        var html = new StringBuilder("""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <title>Preparation Ticket</title>
            <style>
            @page {
                size: 80mm auto;
                margin: 0;
            }
            * {
                box-sizing: border-box;
                margin: 0;
                padding: 0;
            }
            html, body {
                width: 100%;
                margin: 0;
                padding: 0;
                background: #fff;
                color: #000;
                -webkit-print-color-adjust: exact;
                print-color-adjust: exact;
            }
            body {
                font-family: 'Consolas', 'Courier New', 'Lucida Console', monospace;
                font-size: 10px;
                line-height: 1.28;
                font-variant-numeric: tabular-nums;
            }
            .ticket-container {
                width: 64mm;
                max-width: 64mm;
                margin-left: 2mm;
                margin-right: auto;
                padding: 0.5mm 0.5mm 0 0.5mm;
                background: #fff;
                color: #000;
            }
            .header {
                text-align: center;
                margin-bottom: 0.8mm;
            }
            .station-title {
                font-size: 12.5px;
                font-weight: 700;
                letter-spacing: 0.35px;
                margin: 0.2mm 0 0.4mm;
                text-align: center;
                text-transform: uppercase;
            }
            .table-callout {
                font-size: 11px;
                font-weight: 700;
                text-align: center;
                letter-spacing: 0.25px;
                padding: 0.9mm 0;
                border-top: 1px dashed #333;
                border-bottom: 1px dashed #333;
                margin: 0.8mm 0;
                word-break: break-word;
            }
            hr.dash {
                border: 0;
                border-top: 1px dashed #333;
                margin: 1.1mm 0;
            }
            .meta-split {
                display: flex;
                justify-content: space-between;
                align-items: flex-start;
                gap: 1.5mm;
                font-size: 9px;
                line-height: 1.3;
                margin: 0.6mm 0;
            }
            .meta-left {
                flex: 1 1 auto;
                min-width: 0;
                text-align: left;
                word-break: break-word;
                overflow-wrap: anywhere;
            }
            .meta-right {
                flex: 0 0 auto;
                text-align: right;
                white-space: nowrap;
                font-variant-numeric: tabular-nums;
            }
            .meta-label {
                color: #111;
                font-weight: 700;
            }
            .order-note {
                font-size: 9.5px;
                font-weight: 700;
                margin: 0.5mm 0 0.6mm;
                word-break: break-word;
                overflow-wrap: anywhere;
            }
            .items-section {
                margin: 0.6mm 0;
            }
            .items-table {
                width: 100%;
                border-collapse: collapse;
                font-size: 10px;
                line-height: 1.28;
            }
            .items-table thead th {
                font-size: 9px;
                font-weight: 700;
                padding: 0 0 0.8mm 0;
                border-bottom: 1px dashed #333;
                vertical-align: bottom;
            }
            .items-table .col-qty {
                width: 1%;
                text-align: right;
                white-space: nowrap;
                padding-right: 2mm;
                font-variant-numeric: tabular-nums;
            }
            .items-table .col-item {
                width: auto;
                text-align: left;
                word-break: break-word;
                overflow-wrap: break-word;
            }
            .kitchen-items-table .col-qty {
                width: 8mm;
                text-align: left;
                white-space: nowrap;
                padding-right: 1.5mm;
                font-variant-numeric: tabular-nums;
            }
            .kitchen-items-table .col-item {
                width: auto;
                text-align: left;
                word-break: break-word;
                overflow-wrap: break-word;
                padding-right: 2mm;
            }
            .kitchen-items-table .col-details {
                width: 1%;
                text-align: right;
                white-space: nowrap;
                padding-left: 1.5mm;
                font-variant-numeric: tabular-nums;
            }
            .items-table tbody .item-row td {
                padding: 1.2mm 0 0.3mm 0;
                vertical-align: top;
                font-size: 11px;
                font-weight: 700;
            }
            .items-table tbody .item-row td.col-qty {
                font-size: 11.5px;
            }
            .items-table tbody .modifier-row td {
                padding: 0.2mm 0 0.3mm 0;
                vertical-align: top;
                font-size: 9.5px;
                color: #111;
                font-weight: 400;
                word-break: break-word;
                overflow-wrap: break-word;
            }
            .items-table tbody .modifier-row td.col-qty {
                font-weight: 600;
                white-space: nowrap;
                font-variant-numeric: tabular-nums;
            }
            .items-table tbody .note-row td {
                padding: 0.25mm 0 0.35mm 0;
                vertical-align: top;
                font-size: 10px;
                color: #000;
                font-weight: 700;
                word-break: break-word;
                overflow-wrap: anywhere;
            }
            .footer {
                margin-top: 1.6mm;
                text-align: center;
                font-size: 8.5px;
                line-height: 1.3;
                break-inside: avoid;
                page-break-inside: avoid;
            }
            .cut-feed {
                height: 12mm;
                break-inside: avoid;
                page-break-inside: avoid;
            }
            </style></head><body>
            <div class="ticket-container">
            """);

        // Station Header (compact — no logo or store name)
        html.Append("<div class=\"header\">");
        html.Append("<p class=\"station-title\">*** ").Append(Encode(stationName)).Append(" ORDER ***</p>");
        html.Append("</div>");

        // Service Mode & Table Callout
        var mode = string.IsNullOrWhiteSpace(ticket.OrderType) ? "DINING" : ticket.OrderType.ToUpperInvariant();
        var tableText = !string.IsNullOrWhiteSpace(ticket.TableNumber) ? "TABLE: " + ticket.TableNumber : string.Empty;
        var guestText = ticket.HeadCount.HasValue && ticket.HeadCount.Value > 0 ? " (" + ticket.HeadCount.Value + " Guests)" : string.Empty;

        if (!string.IsNullOrWhiteSpace(tableText))
        {
            html.Append("<div class=\"table-callout\">").Append(Encode(tableText)).Append(Encode(guestText)).Append(" · ").Append(Encode(mode)).Append("</div>");
        }
        else
        {
            html.Append("<div class=\"table-callout\">").Append(Encode(mode)).Append("</div>");
        }

        // Order (left) and Date (right) side by side — no Cashier displayed
        var stamp = POS.Shared.Services.BusinessDayClock.ToManilaTime(ticket.CreatedAt)
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        html.Append("<div class=\"meta-split\">")
            .Append("<span class=\"meta-left\"><span class=\"meta-label\">Order:</span> ")
            .Append(Encode(ticket.OrderNumber))
            .Append("</span>")
            .Append("<span class=\"meta-right\"><span class=\"meta-label\">Date:</span> ")
            .Append(Encode(stamp))
            .Append("</span>")
            .Append("</div>");

        if (!string.IsNullOrWhiteSpace(ticket.Notes))
        {
            html.Append("<p class=\"order-note\"><span class=\"meta-label\">Notes:</span> ")
                .Append(Encode(ticket.Notes.Trim()))
                .Append("</p>");
        }

        html.Append("<hr class=\"dash\">");

        // Kitchen uses 3-column (Qty | Item | Details); Bar preserves existing 2-column (Qty | Item)
        bool isKitchen = string.Equals(stationName, "KITCHEN", StringComparison.OrdinalIgnoreCase);
        html.Append("<div class=\"items-section\" aria-label=\"Items\">");
        if (isKitchen)
        {
            html.Append("<table class=\"items-table kitchen-items-table\"><thead><tr>")
                .Append("<th class=\"col-qty\">Qty</th>")
                .Append("<th class=\"col-item\">Item</th>")
                .Append("<th class=\"col-details\">Details</th>")
                .Append("</tr></thead><tbody>");

            foreach (var item in ticket.Items)
            {
                var displayName = !string.IsNullOrWhiteSpace(item.ProductShortCode)
                    ? item.ProductShortCode
                    : item.ProductName;
                var qtyText = item.FormatKitchenQuantity();
                var detailsText = item.FormatKitchenDetails();

                html.Append("<tr class=\"item-row\">")
                    .Append("<td class=\"col-qty\">").Append(Encode(qtyText)).Append("</td>")
                    .Append("<td class=\"col-item\">").Append(Encode(displayName)).Append("</td>")
                    .Append("<td class=\"col-details\">").Append(Encode(detailsText)).Append("</td>")
                    .Append("</tr>");

                if (item.Modifiers != null)
                {
                    foreach (var mod in item.Modifiers)
                    {
                        if (!string.IsNullOrWhiteSpace(mod))
                        {
                            var (modQty, modCleanName) = POS.Shared.Services.ReceiptPresentationHelper.ResolveModifierQuantityAndName(mod);
                            html.Append("<tr class=\"modifier-row\">")
                                .Append("<td class=\"col-qty mod-qty\">").Append(modQty.ToString(CultureInfo.InvariantCulture)).Append("</td>")
                                .Append("<td class=\"col-item modifier-line\">+ ").Append(Encode(modCleanName)).Append("</td>")
                                .Append("<td class=\"col-details\"></td>")
                                .Append("</tr>");
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(item.SpecialInstructions))
                {
                    var notes = item.SpecialInstructions.Split(
                        new[] { '\r', '\n', ',' },
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var note in notes)
                    {
                        if (!string.IsNullOrWhiteSpace(note))
                        {
                            html.Append("<tr class=\"note-row\"><td class=\"col-qty\"></td><td class=\"col-item note-line\" colspan=\"2\">- ")
                                .Append(Encode(note))
                                .Append("</td></tr>");
                        }
                    }
                }
            }
        }
        else
        {
            html.Append("<table class=\"items-table\"><thead><tr>")
                .Append("<th class=\"col-qty\">Qty</th>")
                .Append("<th class=\"col-item\">Item</th>")
                .Append("</tr></thead><tbody>");

            foreach (var item in ticket.Items)
            {
                var displayName = !string.IsNullOrWhiteSpace(item.ProductShortCode)
                    ? item.ProductShortCode
                    : item.ProductName;
                var qtyText = item.Quantity.ToString("0.###", CultureInfo.InvariantCulture) + "x";

                html.Append("<tr class=\"item-row\">")
                    .Append("<td class=\"col-qty\">").Append(Encode(qtyText)).Append("</td>")
                    .Append("<td class=\"col-item\">").Append(Encode(displayName)).Append("</td>")
                    .Append("</tr>");

                if (item.Modifiers != null)
                {
                    foreach (var mod in item.Modifiers)
                    {
                        if (!string.IsNullOrWhiteSpace(mod))
                        {
                            var (modQty, modCleanName) = POS.Shared.Services.ReceiptPresentationHelper.ResolveModifierQuantityAndName(mod);
                            html.Append("<tr class=\"modifier-row\">")
                                .Append("<td class=\"col-qty mod-qty\">").Append(modQty.ToString(CultureInfo.InvariantCulture)).Append("x</td>")
                                .Append("<td class=\"col-item modifier-line\">+ ").Append(Encode(modCleanName)).Append("</td>")
                                .Append("</tr>");
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(item.SpecialInstructions))
                {
                    var notes = item.SpecialInstructions.Split(
                        new[] { '\r', '\n', ',' },
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var note in notes)
                    {
                        if (!string.IsNullOrWhiteSpace(note))
                        {
                            html.Append("<tr class=\"note-row\"><td></td><td class=\"note-line\">- ")
                                .Append(Encode(note))
                                .Append("</td></tr>");
                        }
                    }
                }
            }
        }

        html.Append("</tbody></table></div>");

        // Footer & Trailing Cutter Feed
        html.Append("<hr class=\"dash\">");
        html.Append("<div class=\"footer\">");
        html.Append("<p>PREPARATION TICKET</p>");
        html.Append("<p>Station: ").Append(Encode(stationName)).Append("</p>");
        html.Append("</div>");
        html.Append("<div class=\"cut-feed\"></div>");

        html.Append("</div></body></html>");
        return html.ToString();
    }

    private static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
}
