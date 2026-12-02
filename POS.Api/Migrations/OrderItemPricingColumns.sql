-- Order/held-sale item columns mapped by the API model that only MigrationRunner.Run() (off by default) used to create.
-- Without OrderItems.TargetAmount every offline sale sync fails with HTTP 500.
-- Idempotent and non-destructive: nullable / defaulted columns, safe to run more than once.
-- Production has Database:RunStartupSchemaChecks=false, so apply this manually before deploying the API.
-- Keep in sync with MigrationRunner.OrderItemPricingSchemaStatements.
ALTER TABLE "OrderItems" ADD COLUMN IF NOT EXISTS "PricingMethod" VARCHAR(20) NULL;
ALTER TABLE "OrderItems" ADD COLUMN IF NOT EXISTS "TargetAmount" NUMERIC(18, 2) NULL;
ALTER TABLE "OrderItems" ADD COLUMN IF NOT EXISTS "IsComplimentary" BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE "OrderItems" ADD COLUMN IF NOT EXISTS "ParentProductId" INT NULL;
ALTER TABLE "OrderItemModifiers" ADD COLUMN IF NOT EXISTS "ProductId" INT NULL;
ALTER TABLE "OrderItemModifiers" ADD COLUMN IF NOT EXISTS "Quantity" INT NOT NULL DEFAULT 1;
ALTER TABLE "HeldSaleItems" ADD COLUMN IF NOT EXISTS "PricingMethod" VARCHAR(20) NULL;
ALTER TABLE "HeldSaleItems" ADD COLUMN IF NOT EXISTS "TargetAmount" NUMERIC(18, 2) NULL;
ALTER TABLE "HeldSaleItems" ADD COLUMN IF NOT EXISTS "IsComplimentary" BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE "HeldSaleItems" ADD COLUMN IF NOT EXISTS "ParentProductId" INT NULL;
ALTER TABLE "HeldSaleItemModifiers" ADD COLUMN IF NOT EXISTS "ProductId" INT NULL;
ALTER TABLE "HeldSaleItemModifiers" ADD COLUMN IF NOT EXISTS "Quantity" INT NOT NULL DEFAULT 1;
