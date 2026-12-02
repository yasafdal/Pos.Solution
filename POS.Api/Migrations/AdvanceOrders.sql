-- Advance orders (partial payment / downpayment ledger). Idempotent and additive: safe to re-run.
-- Mirrors MigrationRunner.AdvanceOrderSchemaSql.
BEGIN;
CREATE TABLE IF NOT EXISTS "AdvanceOrders" (
    "AdvanceOrderId" VARCHAR(100) PRIMARY KEY,
    "ReferenceNumber" VARCHAR(40) NOT NULL,
    "BranchId" INTEGER NOT NULL,
    "OutletId" INTEGER NOT NULL,
    "TerminalId" INTEGER NOT NULL,
    "CashierId" VARCHAR(450) NOT NULL,
    "CustomerName" VARCHAR(200) NULL,
    "CustomerPhone" VARCHAR(50) NULL,
    "Notes" VARCHAR(500) NULL,
    "PickupDate" TIMESTAMP WITHOUT TIME ZONE NULL,
    "TotalAmount" NUMERIC(18,2) NOT NULL CHECK ("TotalAmount" > 0),
    "AmountPaid" NUMERIC(18,2) NOT NULL DEFAULT 0 CHECK ("AmountPaid" >= 0 AND "AmountPaid" <= "TotalAmount"),
    "PaymentStatus" VARCHAR(20) NOT NULL,
    "FulfillmentStatus" VARCHAR(30) NOT NULL,
    "CreatedAt" TIMESTAMP WITHOUT TIME ZONE NOT NULL,
    "ServerReceivedAtUtc" TIMESTAMP WITHOUT TIME ZONE NOT NULL,
    "UpdatedAt" TIMESTAMP WITHOUT TIME ZONE NOT NULL,
    "FulfilledAt" TIMESTAMP WITHOUT TIME ZONE NULL,
    "FulfilledBy" VARCHAR(450) NULL,
    "SaleTransactionId" VARCHAR(100) NULL,
    "SaleInvoiceNumber" VARCHAR(50) NULL,
    "SaleOrderId" BIGINT NULL,
    "CancelledAt" TIMESTAMP WITHOUT TIME ZONE NULL,
    "CancelledBy" VARCHAR(450) NULL,
    "CancelReason" VARCHAR(500) NULL,
    "CartJson" TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_AdvanceOrders_ReferenceNumber" ON "AdvanceOrders" ("ReferenceNumber");
CREATE UNIQUE INDEX IF NOT EXISTS "IX_AdvanceOrders_SaleTransactionId" ON "AdvanceOrders" ("SaleTransactionId") WHERE "SaleTransactionId" IS NOT NULL;
CREATE INDEX IF NOT EXISTS "IX_AdvanceOrders_BranchId_PaymentStatus_FulfillmentStatus" ON "AdvanceOrders" ("BranchId", "PaymentStatus", "FulfillmentStatus");

CREATE TABLE IF NOT EXISTS "AdvanceOrderPayments" (
    "PaymentId" VARCHAR(100) PRIMARY KEY,
    "AdvanceOrderId" VARCHAR(100) NOT NULL REFERENCES "AdvanceOrders" ("AdvanceOrderId") ON DELETE RESTRICT,
    "Kind" VARCHAR(10) NOT NULL CHECK ("Kind" IN ('PAYMENT', 'REFUND')),
    "RefundOfPaymentId" VARCHAR(100) NULL,
    "Amount" NUMERIC(18,2) NOT NULL CHECK ("Amount" > 0),
    "TenderedAmount" NUMERIC(18,2) NOT NULL DEFAULT 0,
    "ChangeAmount" NUMERIC(18,2) NOT NULL DEFAULT 0,
    "PaymentMethod" VARCHAR(30) NOT NULL,
    "ReferenceNumber" VARCHAR(100) NULL,
    "PaidAt" TIMESTAMP WITHOUT TIME ZONE NOT NULL,
    "CashierId" VARCHAR(450) NOT NULL,
    "TerminalId" INTEGER NOT NULL,
    "ShiftId" BIGINT NULL,
    "ClientShiftId" VARCHAR(100) NULL,
    "ApprovedBy" VARCHAR(450) NULL,
    "Reason" VARCHAR(255) NULL,
    "ServerReceivedAtUtc" TIMESTAMP WITHOUT TIME ZONE NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_AdvanceOrderPayments_AdvanceOrderId_PaidAt" ON "AdvanceOrderPayments" ("AdvanceOrderId", "PaidAt");
CREATE INDEX IF NOT EXISTS "IX_AdvanceOrderPayments_PaidAt_TerminalId" ON "AdvanceOrderPayments" ("PaidAt", "TerminalId");
CREATE INDEX IF NOT EXISTS "IX_AdvanceOrderPayments_ShiftId" ON "AdvanceOrderPayments" ("ShiftId");

CREATE TABLE IF NOT EXISTS "AdvanceOrderAuditLogs" (
    "AuditId" BIGSERIAL PRIMARY KEY,
    "AdvanceOrderId" VARCHAR(100) NOT NULL,
    "Action" VARCHAR(40) NOT NULL,
    "Detail" VARCHAR(500) NULL,
    "PerformedBy" VARCHAR(450) NOT NULL,
    "ApprovedBy" VARCHAR(450) NULL,
    "TerminalId" INTEGER NOT NULL,
    "CreatedAt" TIMESTAMP WITHOUT TIME ZONE NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_AdvanceOrderAuditLogs_AdvanceOrderId_CreatedAt" ON "AdvanceOrderAuditLogs" ("AdvanceOrderId", "CreatedAt");
COMMIT;
