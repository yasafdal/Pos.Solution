"""Comprehensive verification of POS.Client thermal Acknowledgement Receipt layout and formatting.

Validates:
1. Receipt container width (64mm printable area on 80mm rolls) and balanced minimal margins.
2. Centered ACKNOWLEDGEMENT RECEIPT title, removed legacy fields (Invoice, Type, Terminal), and retained Order/Date/Cashier.
3. 4-column purchased items table (Item | Qty | Price | Amount) with wrapping and tabular figures.
4. Clean transaction summary and minimal footer ("Thank you for your purchase!" only) with cutter feed.
5. WebView2 dynamic roll height configuration in WindowsReceiptPrinter.
6. Live receipt preview parity in ReceiptPreview.razor via iframe.
"""
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[1]
FORMATTER_CS = (REPO_ROOT / "POS.Client/Services/ReceiptHtmlFormatter.cs").read_text(encoding="utf-8-sig")
ESCPOS_CS = (REPO_ROOT / "POS.Client/Services/EscPosReceiptBuilder.cs").read_text(encoding="utf-8-sig")
PRINTER_CS = (REPO_ROOT / "POS.Client/Platforms/Windows/WindowsReceiptPrinter.cs").read_text(encoding="utf-8-sig")
PREVIEW_RAZOR = (REPO_ROOT / "POS.Client/Components/Pages/ReceiptPreview.razor").read_text(encoding="utf-8-sig")


class ThermalReceiptLayoutTests(unittest.TestCase):
    def test_01_printable_width_and_margins(self):
        """Must size container to 64mm and preserve original container padding without global compression."""
        self.assertIn("width: 64mm;", FORMATTER_CS)
        self.assertIn("max-width: 64mm;", FORMATTER_CS)
        self.assertIn("margin-left: 2mm;", FORMATTER_CS)
        self.assertIn("padding: 0.5mm 0.5mm 0 0.5mm;", FORMATTER_CS)
        self.assertIn("size: 80mm auto;", FORMATTER_CS)
        self.assertNotIn("size: 80mm 200mm;", FORMATTER_CS)

    def test_02_title_and_metadata_fields(self):
        """Must display ACKNOWLEDGEMENT RECEIPT and keep only Order (left) and Date (right)."""
        self.assertIn("ACKNOWLEDGEMENT RECEIPT", FORMATTER_CS)
        self.assertIn("ACKNOWLEDGEMENT RECEIPT", ESCPOS_CS)
        self.assertNotIn("SALES RECEIPT", FORMATTER_CS)
        self.assertNotIn("SALES RECEIPT", ESCPOS_CS)
        self.assertIn("meta-split", FORMATTER_CS)
        self.assertIn("Order:</span>", FORMATTER_CS)
        self.assertIn("Date:</span>", FORMATTER_CS)
        self.assertNotIn("Cashier:", FORMATTER_CS)
        self.assertNotIn("Invoice:", FORMATTER_CS)
        self.assertNotIn("Type:", FORMATTER_CS)
        self.assertNotIn("Terminal:", FORMATTER_CS)

    def test_03_items_four_column_table_alignment(self):
        """Purchased items must use Item | Qty | Price | Amount table with wrapping and tabular alignment."""
        self.assertIn(".items-table", FORMATTER_CS)
        self.assertIn("<th class=\"col-item\">Item</th>", FORMATTER_CS)
        self.assertIn("<th class=\"col-qty\">Qty</th>", FORMATTER_CS)
        self.assertIn("<th class=\"col-price\">Price</th>", FORMATTER_CS)
        self.assertIn("<th class=\"col-amount\">Amount</th>", FORMATTER_CS)
        self.assertIn("word-break: break-word;", FORMATTER_CS)
        self.assertIn("font-variant-numeric: tabular-nums;", FORMATTER_CS)
        self.assertIn(".modifier-row", FORMATTER_CS)

    def test_04_header_totals_and_subtle_separators(self):
        """Header must be centered, separators thin dashed, and summary two-column."""
        self.assertIn(".header {", FORMATTER_CS)
        self.assertIn("text-align: center;", FORMATTER_CS)
        self.assertIn("border-top: 1px dashed #333;", FORMATTER_CS)
        self.assertNotIn("border-top: 2px dashed #000;", FORMATTER_CS)
        self.assertIn(".row {", FORMATTER_CS)
        self.assertIn("justify-content: space-between;", FORMATTER_CS)

    def test_05_minimal_footer_and_cutter_feed(self):
        """Footer must keep only Thank you for your purchase! and trailing cutter feed."""
        self.assertIn("Thank you for your purchase!", FORMATTER_CS)
        self.assertNotIn("NOT A BIR TAX INVOICE", FORMATTER_CS)
        self.assertNotIn("For transaction reference only", FORMATTER_CS)
        self.assertNotIn("ReceiptCompanyInfo", FORMATTER_CS)
        self.assertIn("cut-feed", FORMATTER_CS)
        self.assertIn(".cut-feed {", FORMATTER_CS)
        self.assertIn("height: 5mm;", FORMATTER_CS)
        self.assertIn("margin-top: 0.4mm;", FORMATTER_CS)
        self.assertIn("feedLinesBeforeCut: 1, feedLinesNoCut: 2", ESCPOS_CS)
        self.assertNotIn("SetLineSpacing(", ESCPOS_CS)

    def test_06_webview2_dynamic_roll_height(self):
        """WindowsReceiptPrinter must measure rendered DOM height and set dynamic roll height."""
        self.assertIn("settings.PageWidth = 80d / 25.4d;", PRINTER_CS)
        self.assertIn("settings.PageHeight = pageHeightMm / 25.4d;", PRINTER_CS)
        self.assertIn("measuredHeightMm + 4d", PRINTER_CS)
        self.assertIn('settings.PageRanges = "1";', PRINTER_CS)
        self.assertIn("ExecuteScriptAsync", PRINTER_CS)
        self.assertIn("EstimateReceiptHeightMm", PRINTER_CS)
        self.assertNotIn("settings.PageHeight = 200d / 25.4d;", PRINTER_CS)

    def test_07_preview_parity(self):
        """ReceiptPreview must render exact receipt HTML via iframe."""
        self.assertIn("ReceiptHtmlFormatter.Format(receipt)", PREVIEW_RAZOR)
        self.assertIn("receipt-preview-frame", PREVIEW_RAZOR)


if __name__ == "__main__":
    unittest.main()
