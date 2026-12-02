using System.Globalization;
using System.Net;
using System.Text;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Client.Services;

/// <summary>Optimized 80 mm thermal Acknowledgement Receipt formatter with tabular columns and clean typography.</summary>
public static class ReceiptHtmlFormatter
{
    public static string Format(ReceiptDto receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);

        var html = new StringBuilder("""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'">
            <title>Acknowledgement Receipt</title>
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
                font-size: 8px;
                line-height: 1.25;
                font-variant-numeric: tabular-nums;
            }
            .receipt-container {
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
                padding-top: 0;
                margin-bottom: 1.1mm;
            }
            .header > :first-child {
                margin-top: 0;
            }
            .receipt-logo-wrap {
                text-align: center;
                margin-bottom: 0.75mm;
            }
            .receipt-logo {
                max-width: 36mm;
                max-height: 16mm;
                width: auto;
                height: auto;
                object-fit: contain;
                display: block;
                margin: 0 auto;
                filter: grayscale(100%) contrast(135%);
            }
            .header h1 {
                font-size: 11px;
                font-weight: 700;
                margin-bottom: 0.35mm;
                line-height: 1.2;
                text-transform: uppercase;
                word-break: break-word;
            }
            .header .branch-tagline {
                font-size: 7.5px;
                font-weight: 500;
                margin: 0.15mm 0 0.35mm;
                line-height: 1.25;
                text-align: center;
                word-break: break-word;
                overflow-wrap: anywhere;
            }
            .header p {
                font-size: 7.5px;
                margin: 0.15mm 0;
                line-height: 1.25;
            }
            .doc-title {
                font-size: 9px;
                font-weight: 700;
                letter-spacing: 0.35px;
                margin: 0.7mm 0 0.2mm;
                text-align: center;
            }

            hr.dash {
                border: 0;
                border-top: 1px dashed #333;
                margin: 1.1mm 0;
            }
            hr.double-dash {
                border: 0;
                border-top: 1px dashed #333;
                border-bottom: 1px dashed #333;
                height: 3px;
                margin: 1.1mm 0;
            }

            .badge-notice {
                text-align: center;
                font-weight: 700;
                font-size: 8px;
                margin: 0.45mm 0;
            }

            .meta-split {
                display: flex;
                justify-content: space-between;
                align-items: flex-start;
                gap: 1.5mm;
                font-size: 7.5px;
                line-height: 1.3;
                margin: 0.55mm 0;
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
                font-weight: 600;
            }

            .items-section {
                margin: 0.55mm 0;
            }
            .items-table {
                width: 100%;
                border-collapse: collapse;
                font-size: 7.5px;
                line-height: 1.25;
            }
            .items-table thead th {
                font-weight: 700;
                padding: 0 0 0.7mm 0;
                border-bottom: 1px dashed #333;
                vertical-align: bottom;
            }
            .items-table tbody td {
                padding: 0.7mm 0 0.25mm 0;
                vertical-align: top;
            }
            .items-table .col-item {
                text-align: left;
                width: auto;
                word-break: break-word;
                overflow-wrap: break-word;
                padding-right: 1mm;
            }
            .items-table .col-qty,
            .items-table .col-price,
            .items-table .col-amount {
                width: 1%;
                text-align: right;
                white-space: nowrap;
                font-variant-numeric: tabular-nums;
                padding-left: 1.2mm;
            }
            .items-table td.col-item,
            .items-table td.col-amount {
                font-weight: 600;
            }
            .items-table .modifier-row td {
                padding: 0.15mm 0 0.25mm 0;
                font-size: 7px;
                font-weight: 400;
                color: #222;
            }
            .items-table .mod-name {
                padding-left: 2mm;
                text-align: left;
                word-break: break-word;
                overflow-wrap: break-word;
            }
            .items-table .mod-qty,
            .items-table .mod-unit-price,
            .items-table .mod-price {
                text-align: right;
                white-space: nowrap;
                font-variant-numeric: tabular-nums;
                padding-left: 1.2mm;
            }

            .summary-section {
                break-inside: avoid;
                page-break-inside: avoid;
            }
            .row {
                display: flex;
                justify-content: space-between;
                align-items: baseline;
                gap: 2mm;
                font-size: 8px;
                margin: 0.45mm 0;
                line-height: 1.25;
            }
            .row .label {
                flex: 1 1 auto;
                min-width: 0;
                text-align: left;
            }
            .amount {
                flex: 0 0 auto;
                text-align: right;
                white-space: nowrap;
                font-variant-numeric: tabular-nums;
            }
            .row.total {
                font-size: 10px;
                font-weight: 700;
                margin: 0.65mm 0;
            }
            .summary-note {
                font-size: 7.5px;
                color: #222;
                margin: 0.2mm 0 0.45mm;
                word-break: break-word;
            }

            hr.dash.footer-dash {
                margin-bottom: 0.5mm;
            }
            .footer {
                margin-top: 0.4mm;
                margin-bottom: 0;
                text-align: center;
                font-size: 8px;
                line-height: 1.2;
                break-inside: avoid;
                page-break-inside: avoid;
            }
            .cut-feed {
                height: 5mm;
                break-inside: avoid;
                page-break-inside: avoid;
            }
            </style></head><body>
            <div class="receipt-container">
            """);

        // Header
        html.Append("<div class=\"header\">");
        if (POS.Shared.Helpers.ReceiptLogoValidator.IsSafeDataUri(receipt.ReceiptLogoDataUri))
        {
            html.Append("<div class=\"receipt-logo-wrap\"><img class=\"receipt-logo\" src=\"")
                .Append(receipt.ReceiptLogoDataUri!.Trim())
                .Append("\" alt=\"Receipt Logo\"></div>");
        }
        html.Append("<h1>").Append(Encode(receipt.BranchName)).Append("</h1>");
        if (!string.IsNullOrWhiteSpace(receipt.BranchTagline))
        {
            html.Append("<p class=\"branch-tagline\">").Append(Encode(receipt.BranchTagline.Trim())).Append("</p>");
        }
        OptionalLine(html, receipt.BranchAddress);
        OptionalLine(html, receipt.BranchPhone);
        html.Append("<p class=\"doc-title\">ACKNOWLEDGEMENT RECEIPT</p>");
        html.Append("</div>");
        html.Append("<hr class=\"dash\">");

        // Transaction Notices (Reprint, Void, Return)
        if (receipt.IsReprint)
        {
            html.Append("<p class=\"badge-notice\">** REPRINT **</p>");
        }
        if (receipt.IsVoid)
        {
            html.Append("<p class=\"badge-notice\">** TRANSACTION VOIDED **</p>");
            if (!string.IsNullOrWhiteSpace(receipt.VoidReason))
            {
                html.Append("<p style=\"text-align:center; font-size:9px;\">Reason: ").Append(Encode(receipt.VoidReason)).Append("</p>");
            }
        }
        if (receipt.IsReturn)
        {
            html.Append("<p class=\"badge-notice\">** CREDIT MEMO / RETURN **</p>");
            if (!string.IsNullOrWhiteSpace(receipt.ReturnReference))
            {
                html.Append("<p style=\"text-align:center; font-size:9px;\">Ref: ").Append(Encode(receipt.ReturnReference)).Append("</p>");
            }
        }

        // Meta Info (Order on left, Date on right in a single two-column row)
        html.Append("<div class=\"meta-split\">")
            .Append("<span class=\"meta-left\"><span class=\"meta-label\">Order:</span> ")
            .Append(Encode(receipt.OrderNumber))
            .Append("</span>")
            .Append("<span class=\"meta-right\"><span class=\"meta-label\">Date:</span> ")
            .Append(Encode(Timestamp(receipt.CreatedAt)))
            .Append("</span>")
            .Append("</div>");

        // Purchased Items (Item | Qty | Price | Amount)
        html.Append("<hr class=\"dash\"><div class=\"items-section\" aria-label=\"Items\">");
        html.Append("<table class=\"items-table\"><thead><tr>")
            .Append("<th class=\"col-item\">Item</th>")
            .Append("<th class=\"col-qty\">Qty</th>")
            .Append("<th class=\"col-price\">Price</th>")
            .Append("<th class=\"col-amount\">Amount</th>")
            .Append("</tr></thead><tbody>");

        foreach (var item in receipt.Items)
        {
            var displayName = ResolveItemDisplayName(item);
            var qtyText = FormatItemQuantity(item);

            html.Append("<tr class=\"item-row\">")
                .Append("<td class=\"col-item\">").Append(Encode(displayName)).Append("</td>")
                .Append("<td class=\"col-qty\">").Append(Encode(qtyText)).Append("</td>")
                .Append("<td class=\"col-price\">").Append(Encode(Money(item.UnitPrice))).Append("</td>")
                .Append("<td class=\"col-amount\">").Append(Encode(Money(item.LineTotal))).Append("</td>")
                .Append("</tr>");

            foreach (var modifier in item.Modifiers)
            {
                var (modQty, modCleanName) = ReceiptPresentationHelper.ResolveModifierQuantityAndName(
                    modifier.ModifierName, modifier.EffectiveQuantity);
                string modUnitPrice = modifier.AdditionalPrice > 0m
                    ? Money(modifier.AdditionalPrice)
                    : (modifier.AdditionalPrice < 0m ? "-" + Money(Math.Abs(modifier.AdditionalPrice)) : string.Empty);
                string modAmount = modifier.Subtotal > 0m
                    ? "(" + Money(modifier.Subtotal) + ")"
                    : (modifier.Subtotal < 0m
                        ? "(-" + Money(Math.Abs(modifier.Subtotal)) + ")"
                        : (ReceiptPresentationHelper.ShouldShowFreeModifierLabel(item, modifier) ? "(Free)" : string.Empty));

                html.Append("<tr class=\"modifier-row\">")
                    .Append("<td class=\"col-item mod-name\">+ ").Append(Encode(modCleanName)).Append("</td>")
                    .Append("<td class=\"col-qty mod-qty\">").Append(modQty.ToString(CultureInfo.InvariantCulture)).Append("</td>")
                    .Append("<td class=\"col-price mod-unit-price\">").Append(Encode(modUnitPrice)).Append("</td>")
                    .Append("<td class=\"col-amount mod-price\">").Append(Encode(modAmount)).Append("</td>")
                    .Append("</tr>");
            }
        }

        html.Append("</tbody></table></div>");

        // Transaction Summary
        html.Append("<div class=\"summary-section\">");
        if (receipt.DiscountAmount > 0)
        {
            html.Append("<hr class=\"dash\">");
            var dLabel = string.IsNullOrWhiteSpace(receipt.DiscountCode) ? "Discount" : $"Discount ({receipt.DiscountCode})";
            Row(html, dLabel, "-" + Money(receipt.DiscountAmount));
            if (!string.IsNullOrWhiteSpace(receipt.CustomerCardNumber))
            {
                html.Append("<p class=\"summary-note\">SC/PWD ID: ").Append(Encode(receipt.CustomerCardNumber)).Append("</p>");
            }
        }

        html.Append("<hr class=\"double-dash\">");
        RowClass(html, "TOTAL", Money(receipt.TotalAmount), "total");
        html.Append("<hr class=\"dash\">");

        if (receipt.Payments.Any())
        {
            foreach (var payment in receipt.Payments)
            {
                Row(html, "Payment: " + payment.PaymentMethod, Money(ResolveDisplayedPaymentAmount(payment)));
                Row(html, "Change", Money(payment.ChangeAmount));
                if (!string.IsNullOrWhiteSpace(payment.ReferenceNumber))
                {
                    html.Append("<p class=\"summary-note\">Reference: ").Append(Encode(payment.ReferenceNumber)).Append("</p>");
                }
            }
        }

        var summary = ReceiptPresentationHelper.Summarize(receipt);
        Row(html, "Total Items", summary.TotalItemsDisplay);
        if (summary.WeightTotals.Count == 1)
        {
            Row(html, "Total Weight", summary.WeightTotals[0].FormattedWithUnit);
        }
        else if (summary.WeightTotals.Count > 1)
        {
            foreach (var wt in summary.WeightTotals)
            {
                Row(html, $"Total Weight ({wt.Unit})", wt.FormattedWithUnit);
            }
        }
        html.Append("</div>");

        // Footer & Trailing Cutter Feed
        html.Append("<hr class=\"dash footer-dash\">");
        html.Append("<div class=\"footer\"><p>Thank you for your purchase!</p></div>");
        html.Append("<div class=\"cut-feed\"></div>");
        html.Append("</div></body></html>");

        return html.ToString();
    }

    internal static string ResolveItemDisplayName(OrderItemResponseDto item)
    {
        var displayName = !string.IsNullOrWhiteSpace(item.ProductShortCode)
            ? item.ProductShortCode
            : item.ProductName;

        return item.IsComplimentary
            ? $"{displayName} [COMPLIMENTARY]"
            : displayName;
    }

    internal static string FormatItemQuantity(OrderItemResponseDto item)
    {
        var qtyText = CartItem.FormatQuantity(item.Quantity);
        if (ReceiptPresentationHelper.IsWeightBasedItem(item))
        {
            var unit = ReceiptPresentationHelper.ResolveDisplayUnit(item) ?? "kg";
            return $"{qtyText} {unit}";
        }

        return qtyText;
    }

    private static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
    private static string Money(decimal value) => ReceiptPresentationHelper.FormatMoney(value, "Php");
    private static string Timestamp(DateTime value) =>
        POS.Shared.Services.BusinessDayClock.ToManilaTime(value).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Returns actual tendered amount received for receipt display, falling back to applied amount for legacy rows.</summary>
    internal static decimal ResolveDisplayedPaymentAmount(PaymentResponseDto payment) =>
        payment.AmountTendered > 0m ? payment.AmountTendered : payment.Amount;

    private static void OptionalLine(StringBuilder html, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            html.Append("<p>").Append(Encode(text)).Append("</p>");
    }

    private static void Row(StringBuilder html, string label, string amount) =>
        html.Append("<div class=\"row\"><span class=\"label\">").Append(Encode(label))
            .Append("</span><span class=\"amount\">").Append(Encode(amount)).Append("</span></div>");

    private static void RowClass(StringBuilder html, string label, string amount, string cssClass) =>
        html.Append("<div class=\"row ").Append(Encode(cssClass)).Append("\"><span class=\"label\">").Append(Encode(label))
            .Append("</span><span class=\"amount\">").Append(Encode(amount)).Append("</span></div>");
}
