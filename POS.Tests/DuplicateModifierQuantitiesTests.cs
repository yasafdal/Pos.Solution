using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using POS.Api.Controllers;
using POS.Api.Models;
using POS.Api.Services;
using POS.Client.Data;
using POS.Client.Services;
using POS.Shared.Constants;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Tests;

public static partial class Program
{
    private static void SimulateAdjustModifierQty(
        Dictionary<int, int> groupDict,
        int maxSelections,
        int optionId,
        int delta,
        out bool rejectedByMax)
    {
        rejectedByMax = false;
        int current = groupDict.TryGetValue(optionId, out var q) && q > 0 ? q : 0;
        int next = current + delta;

        if (delta > 0)
        {
            int total = groupDict.Values.Where(v => v > 0).Sum();
            if (maxSelections > 0 && total + delta > maxSelections)
            {
                rejectedByMax = true;
                return;
            }
            groupDict[optionId] = next;
        }
        else
        {
            if (next <= 0)
                groupDict.Remove(optionId);
            else
                groupDict[optionId] = next;
        }
    }

    private static DefaultHttpContext CreateDupModHttpContext(string username, string role, int branchId, int terminalId)
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.Name, username),
            new Claim(ClaimTypes.Role, role),
            new Claim("branch_id", branchId.ToString()),
            new Claim("terminal_id", terminalId.ToString())
        };
        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
        };
    }

    // DUP-MOD-01: Stepper 1->2->3->2->0 lifecycle, Burger example math, no double-multiplication, MaxSelections guard & Held Sale SQLite restart
    private static async Task TestDupMod01_StepperLifecycleCartMathLimitsAndHeldSaleRestart()
    {
        using var scope = new TempLocalDbScope("dup_mod01");
        var dayUtc = new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc);
        SetDeterministicManilaClock(dayUtc);

        try
        {
            await SeedOfflineBaselineAsync(configureOpeningFund: true, openingFund: 1000m, lastInvoiceNumber: 0);
            using (var seedLocal = new LocalPosDbContext())
            {
                seedLocal.Products.Add(new LocalProduct
                {
                    ProductId = 40,
                    CategoryId = 1,
                    CategoryName = "Burgers",
                    Name = "Burger",
                    Price = 100m,
                    PricingMethod = PricingMethods.Fixed,
                    UnitOfMeasure = "pc",
                    TaxName = "VATable",
                    IsKitchenItem = true,
                    IsActive = true
                });
                await seedLocal.SaveChangesAsync();
            }

            var iceCream = new ModifierOptionDto { ModifierOptionId = 901, ModifierGroupId = 50, Name = "Ice Cream", Price = 30m, DisplayOrder = 1, IsActive = true };
            var extraCheese = new ModifierOptionDto { ModifierOptionId = 902, ModifierGroupId = 50, Name = "Extra Cheese", Price = 20m, DisplayOrder = 2, IsActive = true };
            var bacon = new ModifierOptionDto { ModifierOptionId = 903, ModifierGroupId = 50, ProductId = 41, Name = "Bacon", Price = 25m, DisplayOrder = 3, IsActive = true };

            // Steps 1-5: Select Ice Cream once -> 2 -> 3 -> 2 -> remove completely
            var qtyMap = new Dictionary<int, int>();
            SimulateAdjustModifierQty(qtyMap, 0, iceCream.ModifierOptionId, +1, out bool rej);
            Assert(!rej && qtyMap[901] == 1 && iceCream.Price * qtyMap[901] == 30m, "Step 1: Ice Cream x1 must equal ₱30.");

            SimulateAdjustModifierQty(qtyMap, 0, iceCream.ModifierOptionId, +1, out rej);
            Assert(!rej && qtyMap[901] == 2 && iceCream.Price * qtyMap[901] == 60m, "Step 2: Ice Cream x2 must equal ₱60.");

            SimulateAdjustModifierQty(qtyMap, 0, iceCream.ModifierOptionId, +1, out rej);
            Assert(!rej && qtyMap[901] == 3 && iceCream.Price * qtyMap[901] == 90m, "Step 3: Ice Cream x3 must equal ₱90.");

            SimulateAdjustModifierQty(qtyMap, 0, iceCream.ModifierOptionId, -1, out rej);
            Assert(!rej && qtyMap[901] == 2 && iceCream.Price * qtyMap[901] == 60m, "Step 4: Ice Cream decreased back to 2 must equal ₱60.");

            SimulateAdjustModifierQty(qtyMap, 0, iceCream.ModifierOptionId, -1, out _);
            SimulateAdjustModifierQty(qtyMap, 0, iceCream.ModifierOptionId, -1, out _);
            Assert(!qtyMap.ContainsKey(901), "Step 5: Quantity reaching 0 must remove modifier from selection map.");

            // Enforce MaxSelections cap when configured on a group (e.g. MaxSelections = 3)
            var cappedMap = new Dictionary<int, int>();
            SimulateAdjustModifierQty(cappedMap, 3, 901, +1, out _);
            SimulateAdjustModifierQty(cappedMap, 3, 901, +1, out _);
            SimulateAdjustModifierQty(cappedMap, 3, 903, +1, out bool rejAt3);
            SimulateAdjustModifierQty(cappedMap, 3, 903, +1, out bool rejAt4);
            Assert(!rejAt3 && rejAt4 && cappedMap.Values.Sum() == 3, "MaxSelections=3 must allow sum=3 and block 4th increment.");

            // Step 6-7: Select Ice Cream x2 (₱60), Extra Cheese x1 (₱20), Bacon x3 (₱75) => Modifier total = ₱155
            SimulateAdjustModifierQty(qtyMap, 0, iceCream.ModifierOptionId, +1, out _);
            SimulateAdjustModifierQty(qtyMap, 0, iceCream.ModifierOptionId, +1, out _);
            SimulateAdjustModifierQty(qtyMap, 0, extraCheese.ModifierOptionId, +1, out _);
            SimulateAdjustModifierQty(qtyMap, 0, bacon.ModifierOptionId, +1, out _);
            SimulateAdjustModifierQty(qtyMap, 0, bacon.ModifierOptionId, +1, out _);
            SimulateAdjustModifierQty(qtyMap, 0, bacon.ModifierOptionId, +1, out _);

            var selectedMods = new List<ModifierOptionDto>
            {
                new() { ModifierOptionId = 901, ModifierGroupId = 50, Name = "Ice Cream", Price = 30m, Quantity = qtyMap[901], DisplayOrder = 1, IsActive = true },
                new() { ModifierOptionId = 902, ModifierGroupId = 50, Name = "Extra Cheese", Price = 20m, Quantity = qtyMap[902], DisplayOrder = 2, IsActive = true },
                new() { ModifierOptionId = 903, ModifierGroupId = 50, ProductId = 41, Name = "Bacon", Price = 25m, Quantity = qtyMap[903], DisplayOrder = 3, IsActive = true }
            };
            Assert(selectedMods.Sum(m => m.Subtotal) == 155m, "Total modifier subtotal must equal ₱155 (60 + 20 + 75).");

            var session = CreateOfflineTestSession(CreateSyntheticJwt("cashier1", "Cashier"), "cashier1", "Cashier");
            using var cart = new CartService(session);
            var burger = new ProductDto { ProductId = 40, CategoryId = 1, Name = "Burger", Price = 100m, PricingMethod = PricingMethods.Fixed, TaxName = "VATable", IsKitchenItem = true, IsActive = true };

            cart.AddItem(burger, 1, selectedMods);
            Assert(cart.Items.Count == 1, "Single Burger line expected in cart.");
            var line = cart.Items[0];
            Assert(line.SelectedModifiers.Count == 3, "CartItem must store 3 consolidated modifier entries, not 6 duplicates.");
            Assert(line.UnitPrice == 255m && line.LineTotal == 255m && cart.Subtotal == 255m,
                $"Expected Burger UnitPrice=255 and LineTotal=255, got UnitPrice={line.UnitPrice}, LineTotal={line.LineTotal}.");

            // Parent quantity > 1 must NEVER double-multiply modifier quantities
            cart.IncreaseQuantity(line);
            Assert(line.Quantity == 2m && line.UnitPrice == 255m && line.LineTotal == 510m && cart.Subtotal == 510m,
                $"2 Burgers with ₱155 modifiers each must total ₱510 (not double-multiplied), got {line.LineTotal}.");
            cart.DecreaseQuantity(line);
            Assert(line.Quantity == 1m && line.LineTotal == 255m, "Decreasing Burger back to 1 must restore ₱255.");

            // Distinct modifier quantity creates separate line; identical modifier quantities merge
            cart.AddItem(burger, 1, new List<ModifierOptionDto>
            {
                new() { ModifierOptionId = 901, ModifierGroupId = 50, Name = "Ice Cream", Price = 30m, Quantity = 1, IsActive = true }
            });
            Assert(cart.Items.Count == 2 && cart.Subtotal == 255m + 130m, "Burger with Ice Cream x1 must stay separate from Ice Cream x2 + Cheese + Bacon.");
            cart.RemoveItem(cart.Items[1]);

            // Discount & VAT calculation check on ₱255 VATable item (10% manual discount => 25.50 off, Total = 229.50)
            var calcReq = cart.BuildCalculationRequest("VAT-Registered");
            calcReq.DiscountCode = "MANUAL";
            calcReq.ManualDiscountPercentage = 10m;
            var calcRes = new LocalDiscountCalculationService().CalculateOrder(calcReq);
            Assert(calcRes.Subtotal == 255m && calcRes.DiscountAmount == 25.50m && calcRes.TotalAmount == 229.50m,
                $"Discount calculation mismatch on duplicate-modifier item: Subtotal={calcRes.Subtotal}, Disc={calcRes.DiscountAmount}, Total={calcRes.TotalAmount}.");

            // Held Sale offline SQLite persistence & simulated restart recovery
            using var offlineHttp = new HttpClient(new InProcSyncHandler(_ => throw new HttpRequestException("Offline"))) { BaseAddress = new Uri("http://localhost/") };
            var offlineConn = new ToggleableConnectivityService();
            offlineConn.SetOnline(false);
            var heldSvcBeforeRestart = new ClientHeldSaleService(offlineHttp, offlineConn, session);
            var heldCreated = await heldSvcBeforeRestart.CreateHeldSaleAsync(new HeldSaleCreateDto
            {
                BranchId = 1,
                OutletId = 1,
                TerminalId = 1,
                CashierId = "cashier1",
                CustomerName = "Walk-in",
                Subtotal = cart.Subtotal,
                TotalAmount = cart.TotalAmount,
                Items = cart.Items.Select(ci => new HeldSaleItemDto
                {
                    ProductId = ci.ProductId,
                    ProductName = ci.ProductName,
                    Quantity = ci.Quantity,
                    BasePrice = ci.BasePrice,
                    LineTotal = ci.LineTotal,
                    PricingMethod = ci.PricingMethod,
                    TaxName = ci.TaxName ?? "VATable",
                    IsKitchenItem = ci.IsKitchenItem,
                    Modifiers = ci.SelectedModifiers.Select(m => new HeldSaleModifierDto
                    {
                        ModifierOptionId = m.ModifierOptionId,
                        ProductId = m.ProductId,
                        ModifierName = m.Name,
                        AdditionalPrice = m.Price,
                        Quantity = m.EffectiveQuantity
                    }).ToList()
                }).ToList()
            });
            Assert(heldCreated != null, "Offline HeldSale creation must succeed.");

            // Fresh service + fresh CartService simulating app restart
            var heldSvcAfterRestart = new ClientHeldSaleService(offlineHttp, offlineConn, session);
            var resumed = await heldSvcAfterRestart.ResumeHeldSaleAsync(heldCreated!.HeldSaleId, 1);
            Assert(resumed != null && resumed.Items.Count == 1 && resumed.Items[0].Modifiers.Count == 3, "Resumed held sale must retain 3 modifiers.");

            using var cartAfterRestart = new CartService(session);
            cartAfterRestart.RestoreHeldSale(resumed!);
            var restoredItem = cartAfterRestart.Items.Single();
            Assert(restoredItem.UnitPrice == 255m &&
                   restoredItem.LineTotal == 255m &&
                   restoredItem.SelectedModifiers.Single(m => m.ModifierOptionId == 901).EffectiveQuantity == 2 &&
                   restoredItem.SelectedModifiers.Single(m => m.ModifierOptionId == 902).EffectiveQuantity == 1 &&
                   restoredItem.SelectedModifiers.Single(m => m.ModifierOptionId == 903).EffectiveQuantity == 3,
                "Restored HeldSale after restart must preserve exact modifier quantities (2, 1, 3) and ₱255 total.");
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }

    // DUP-MOD-02: Offline SQLite checkout, restart reload, Online Sync + retry idempotency, linked modifier stock (parentQty*modQty), Void restock & Receipts/Transactions
    private static async Task TestDupMod02_OfflineSqliteRestartSyncRetryInventoryVoidAndReceipts()
    {
        using var scope = new TempLocalDbScope("dup_mod02");
        var dayUtc = new DateTime(2026, 11, 20, 7, 0, 0, DateTimeKind.Utc);
        SetDeterministicManilaClock(dayUtc);

        try
        {
            var (conn, serverDb, priorShift) = await CreateTestEnvAsync();
            await using var cleanup = conn;

            priorShift.Status = "CLOSED";
            priorShift.OpenedAt = dayUtc.AddDays(-1);
            priorShift.ClosedAt = dayUtc.AddDays(-1).AddHours(8);

            serverDb.Users.Add(new User
            {
                Username = "sup_dup",
                PasswordHash = "hashed",
                Role = "Manager",
                PinCode = "9876",
                IsActive = true
            });

            serverDb.Categories.Add(new Category { CategoryId = 1, Name = "Burgers", IsActive = true });
            serverDb.Products.AddRange(
                new Product { ProductId = 40, CategoryId = 1, Name = "Burger", ProductType = "Standard", PricingMethod = PricingMethods.Fixed, UnitOfMeasure = "pc", Price = 100m, IsKitchenItem = true, IsActive = true },
                new Product { ProductId = 41, CategoryId = 1, Name = "Bacon Strip Portion", ProductType = "Standard", PricingMethod = PricingMethods.Fixed, UnitOfMeasure = "pc", Price = 25m, IsKitchenItem = true, IsActive = true });

            serverDb.BranchInventories.AddRange(
                new BranchInventory { BranchId = 1, ProductId = 40, StockQuantity = 30, LastUpdated = dayUtc },
                new BranchInventory { BranchId = 1, ProductId = 41, StockQuantity = 50, LastUpdated = dayUtc });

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
                    new LocalProduct { ProductId = 40, CategoryId = 1, CategoryName = "Burgers", Name = "Burger", Price = 100m, PricingMethod = PricingMethods.Fixed, UnitOfMeasure = "pc", TaxName = "VATable", IsKitchenItem = true, IsActive = true },
                    new LocalProduct { ProductId = 41, CategoryId = 1, CategoryName = "Burgers", Name = "Bacon Strip Portion", Price = 25m, PricingMethod = PricingMethods.Fixed, UnitOfMeasure = "pc", TaxName = "VATable", IsKitchenItem = true, IsActive = true });
                await seedLocal.SaveChangesAsync();
            }

            using var offlineHttp = new HttpClient(new InProcSyncHandler(_ => throw new HttpRequestException("Offline"))) { BaseAddress = new Uri("http://localhost/") };
            var session = CreateOfflineTestSession(CreateSyntheticJwt("cashier1", "Cashier"), "cashier1", "Cashier");

            var shift = await ShiftSession.OpenAsync(offlineHttp, new OpenShiftDto
            {
                BranchId = 1,
                TerminalId = 1,
                OpeningFloat = 1000m,
                ClientShiftId = "shift-dup-mod02"
            }, "cashier1", offline: true);

            // Legacy JSON compatibility check: ModifiersJson without "Quantity" must default to EffectiveQuantity == 1
            var legacyDeserialized = JsonSerializer.Deserialize<List<OrderItemModifierCreateDto>>(
                "[{\"ModifierOptionId\":902,\"ModifierName\":\"Extra Cheese\",\"AdditionalPrice\":20.00}]")!;
            Assert(legacyDeserialized.Count == 1 && legacyDeserialized[0].EffectiveQuantity == 1 && legacyDeserialized[0].Subtotal == 20m,
                "Legacy ModifiersJson without Quantity field must default to Quantity=1.");

            var createDto = new OrderCreateDto
            {
                ShiftId = shift.ShiftId,
                ClientShiftId = shift.ClientShiftId,
                BranchId = 1,
                OutletId = 1,
                TerminalId = 1,
                CashierId = "cashier1",
                OrderType = "DINING",
                Items = new List<OrderItemCreateDto>
                {
                    new()
                    {
                        ProductId = 40,
                        ProductName = "Burger",
                        Quantity = 1m,
                        BasePrice = 100m,
                        PricingMethod = PricingMethods.Fixed,
                        TaxName = "VATable",
                        IsKitchenItem = true,
                        Modifiers = new List<OrderItemModifierCreateDto>
                        {
                            new() { ModifierOptionId = 901, ModifierName = "Ice Cream", AdditionalPrice = 30m, Quantity = 2 },
                            new() { ModifierOptionId = 902, ModifierName = "Extra Cheese", AdditionalPrice = 20m, Quantity = 1 },
                            new() { ModifierOptionId = 903, ProductId = 41, ModifierName = "Bacon", AdditionalPrice = 25m, Quantity = 3 }
                        }
                    }
                }
            };

            OfflineCheckoutResultDto checkoutRes;
            using (var coDb = new LocalPosDbContext())
            {
                checkoutRes = await new OfflineCheckoutService(coDb, session).ProcessSaleAsync(createDto, 300m, "CASH", null, "cashier1");
            }
            Assert(checkoutRes.Success && checkoutRes.Receipt != null, $"Offline checkout must succeed: {checkoutRes.ErrorMessage}");
            Assert(checkoutRes.Receipt!.TotalAmount == 255m && checkoutRes.ChangeAmount == 45m,
                $"Expected Total=255 and Change=45, got Total={checkoutRes.Receipt!.TotalAmount}, Change={checkoutRes.ChangeAmount}.");

            // Simulate app restart: fresh LocalPosDbContext reading persisted SQLite row & ModifiersJson
            using (var restartDb = new LocalPosDbContext())
            {
                var savedLocalItem = await restartDb.OrderItems.AsNoTracking().SingleAsync();
                var rawMods = JsonSerializer.Deserialize<List<OrderItemModifierCreateDto>>(savedLocalItem.ModifiersJson!)!;
                Assert(rawMods.Count == 3 &&
                       rawMods[0].Quantity == 2 && rawMods[0].Subtotal == 60m &&
                       rawMods[1].Quantity == 1 && rawMods[1].Subtotal == 20m &&
                       rawMods[2].Quantity == 3 && rawMods[2].Subtotal == 75m,
                    "SQLite ModifiersJson after restart must retain 3 consolidated modifiers with exact quantities (2, 1, 3).");

                var savedReceipt = await OfflineCheckoutService.LoadSavedReceiptFromDbAsync(restartDb, checkoutRes.LocalTransactionId!, session);
                Assert(savedReceipt != null && savedReceipt.TotalAmount == 255m && savedReceipt.Items.Single().Modifiers.Sum(m => m.Subtotal) == 155m,
                    "LoadSavedReceiptFromDbAsync after restart must reconstruct exact modifier quantities and ₱155 modifier subtotal.");
            }

            // Receipt (HTML + ESC/POS 58mm & 80mm) & Kitchen Prep Ticket verification
            var rcpt = checkoutRes.Receipt!;
            var (htmlReceipt, esc58, esc80, _, _) = RenderAllFormats(rcpt);
            var prepTickets = PreparationTicketRouter.GenerateTickets(rcpt, "Kitchen-1", "Bar-1");
            var kitchenTicket = prepTickets.Single(t => t.Station == "KITCHEN");

            Assert(htmlReceipt.Contains("<td class=\"col-item mod-name\">+ Ice Cream</td><td class=\"col-qty mod-qty\">2</td><td class=\"col-price mod-unit-price\">Php30.00</td><td class=\"col-amount mod-price\">(Php60.00)</td>", StringComparison.Ordinal) &&
                   htmlReceipt.Contains("<td class=\"col-item mod-name\">+ Extra Cheese</td><td class=\"col-qty mod-qty\">1</td><td class=\"col-price mod-unit-price\">Php20.00</td><td class=\"col-amount mod-price\">(Php20.00)</td>", StringComparison.Ordinal) &&
                   htmlReceipt.Contains("<td class=\"col-item mod-name\">+ Bacon</td><td class=\"col-qty mod-qty\">3</td><td class=\"col-price mod-unit-price\">Php25.00</td><td class=\"col-amount mod-price\">(Php75.00)</td>", StringComparison.Ordinal),
                "HTML receipt must align modifier quantities in the Qty column and display unit price and subtotal.");

            Assert(esc58.Contains("  + Ice Cream", StringComparison.Ordinal) &&
                   esc58.Contains("                 2    Php30.00  (Php60.00)", StringComparison.Ordinal) &&
                   esc80.Contains("  + Ice Cream                      2      Php30.00    (Php60.00)", StringComparison.Ordinal) &&
                   esc80.Contains("  + Extra Cheese                   1      Php20.00    (Php20.00)", StringComparison.Ordinal) &&
                   esc80.Contains("  + Bacon                          3      Php25.00    (Php75.00)", StringComparison.Ordinal),
                "ESC/POS 58mm & 80mm receipts must align modifier quantities in the Qty column with unit price and subtotal.");

            Assert(kitchenTicket.Items.Single().Modifiers.SequenceEqual(new[] { "2x Ice Cream", "Extra Cheese", "3x Bacon" }),
                "Kitchen prep ticket DTO must preserve modifier entries ('2x Ice Cream', 'Extra Cheese', '3x Bacon').");
            string dupKitchenHtml = PreparationTicketHtmlFormatter.Format(kitchenTicket);
            var dupKitchenLines80 = DecodeEscPosLines(EscPosReceiptBuilder.BuildPreparationTicket(kitchenTicket, CreateReceiptTestPrinterConfig(80)));
            Assert(dupKitchenHtml.Contains("<td class=\"col-qty mod-qty\">2</td><td class=\"col-item modifier-line\">+ Ice Cream</td>", StringComparison.Ordinal) &&
                   dupKitchenHtml.Contains("<td class=\"col-qty mod-qty\">1</td><td class=\"col-item modifier-line\">+ Extra Cheese</td>", StringComparison.Ordinal) &&
                   dupKitchenHtml.Contains("<td class=\"col-qty mod-qty\">3</td><td class=\"col-item modifier-line\">+ Bacon</td>", StringComparison.Ordinal) &&
                   dupKitchenLines80.Contains("2     + Ice Cream") &&
                   dupKitchenLines80.Contains("1     + Extra Cheese") &&
                   dupKitchenLines80.Contains("3     + Bacon"),
                "Kitchen HTML and ESC/POS must align modifier quantities directly in the Qty column.");

            // Sync offline sale -> POS.Api + replay retry idempotency + linked stock deduction + Transaction History + Void restock
            var syncCtrl = CreateTerminalSyncController(serverDb);
            var cashCtrl = CreateController(serverDb, "POS-1", "Terminal");
            OfflineTransactionSyncRequest? capturedSyncReq = null;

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
                    capturedSyncReq = dto;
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
                Assert(await syncSvc.UploadTransactionAsync(queue[0], inProcHttp), "SHIFT_OPEN sync must succeed.");
                Assert(await syncSvc.UploadTransactionAsync(queue[1], inProcHttp), "Order sync must succeed.");
            }

            // Replay exact sync payload to verify retry idempotency (zero duplicate OrderItemModifiers or double stock deduction)
            Assert(capturedSyncReq != null, "Sync request must have been captured.");
            var replayAction = await syncCtrl.SyncTransaction(capturedSyncReq!);
            Assert(replayAction.Result is OkObjectResult, "Idempotent sync retry must return 200 OK.");

            var srvOrder = await serverDb.Orders
                .Include(o => o.OrderItems).ThenInclude(i => i.OrderItemModifiers)
                .SingleAsync();
            var srvItem = srvOrder.OrderItems.Single();
            Assert(srvItem.ModifierTotal == 155m && srvItem.UnitPrice == 255m && srvItem.LineTotal == 255m,
                $"Server OrderItem pricing mismatch: ModTotal={srvItem.ModifierTotal}, Unit={srvItem.UnitPrice}, Line={srvItem.LineTotal}.");
            Assert(srvItem.OrderItemModifiers.Count == 3,
                $"Server OrderItemModifiers must contain 3 rows (zero duplicates on sync or retry), got {srvItem.OrderItemModifiers.Count}.");
            Assert(srvItem.OrderItemModifiers.Single(m => m.ModifierOptionId == 901).Quantity == 2 &&
                   srvItem.OrderItemModifiers.Single(m => m.ModifierOptionId == 902).Quantity == 1 &&
                   srvItem.OrderItemModifiers.Single(m => m.ModifierOptionId == 903).Quantity == 3,
                "Server OrderItemModifiers must persist exact Quantity values (2, 1, 3).");

            var baconInvAfterSale = await serverDb.BranchInventories.AsNoTracking().SingleAsync(bi => bi.ProductId == 41);
            var baconLogs = await serverDb.StockAdjustments.AsNoTracking().Where(s => s.ProductId == 41).ToListAsync();
            Assert(baconInvAfterSale.StockQuantity == 47 && baconLogs.Count == 1 && baconLogs[0].Quantity == 3,
                $"Linked modifier Bacon x3 must deduct 3 units in 1 StockAdjustment row (50 -> 47), got Stock={baconInvAfterSale.StockQuantity}, Logs={baconLogs.Count}.");

            // Online ReceiptService & TransactionsController report verification
            var receiptService = new POS.Api.Services.ReceiptService(serverDb);
            var onlineReceipt = await receiptService.GetReceiptAsync(srvOrder.OrderId, isReprint: true);
            Assert(onlineReceipt != null &&
                   onlineReceipt.Items.Single().Modifiers.Count == 3 &&
                   onlineReceipt.Items.Single().Modifiers.Sum(m => m.Subtotal) == 155m,
                "ReceiptService online reprint must preserve Quantity and Subtotal=155.");

            var txCtrl = new TransactionsController(serverDb, receiptService)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = CreateDupModHttpContext("sup_dup", "Manager", branchId: 1, terminalId: 1)
                }
            };
            var txRes = await txCtrl.GetTransactions(null, null, 1, 1, null, null, null, null, null, null, null);
            var txOk = txRes.Result as OkObjectResult;
            var txList = txOk?.Value as IEnumerable<OrderResponseDto>;
            var txOrder = txList?.Single(t => t.OrderId == srvOrder.OrderId);
            Assert(txOrder != null &&
                   txOrder.Items.Single().Modifiers.Single(m => m.ModifierOptionId == 901).Quantity == 2 &&
                   txOrder.Items.Single().Modifiers.Single(m => m.ModifierOptionId == 903).Subtotal == 75m,
                "TransactionsController report must retain exact modifier quantities and subtotals.");

            // Void transaction via ReturnsController must restore all 3 units of Bacon (47 -> 50)
            var returnsCtrl = new ReturnsController(serverDb)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = CreateDupModHttpContext("cashier1", "Cashier", branchId: 1, terminalId: 1)
                }
            };
            var voidRes = await returnsCtrl.VoidTransaction(new VoidRequestDto
            {
                OriginalOrderId = srvOrder.OrderId,
                VoidReason = "Customer changed order",
                ApprovedByPinOrUsername = "9876"
            });
            Assert(voidRes.Result is OkObjectResult, "VoidTransaction with supervisor PIN must succeed.");

            var baconInvAfterVoid = await serverDb.BranchInventories.AsNoTracking().SingleAsync(bi => bi.ProductId == 41);
            Assert(baconInvAfterVoid.StockQuantity == 50,
                $"Void restock must restore all 3 units of Bacon (47 -> 50), got {baconInvAfterVoid.StockQuantity}.");
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }
}
