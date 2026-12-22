/*
 * seed-dispatch-chain.sql — W4 dispatch seed for measure-w1-w5.sh.
 *
 * Inserts, directly into the throwaway b4_perf_* database ONLY (the measure
 * script refuses any other database), a chain of dispatchable fulfillment
 * orders in the post-pick "Packed" state that POST /api/v1/fulfillment/{id}/
 * dispatch requires (FUL-030, INV-024/026):
 *
 *   Customer + Product
 *   60 x (SalesOrder "SO-PERF-D*" in status 'In Fulfillment' — the only status
 *         from which SAL-031 allows the dispatch advance to Shipped
 *         + line + Reservation (status Picked=3, StagingLocationId set)
 *         + FulfillmentOrder (Status='Packed') + FulfillmentLine (QtyPicked))
 *   StockBalance at Staging (OnHand 5000, Reserved 120) and at Storage
 *   ProductCost for the product/warehouse (WAC-04 outbound requirement)
 *
 * The measure script dispatches 50 of the 60 orders; 10 spare absorb a
 * single failed attempt without invalidating the run.
 *
 * No DROP/TRUNCATE/DELETE. Inserts only, all guarded by existence checks.
 */
SET NOCOUNT ON;
-- sqlcmd sessions run QUOTED_IDENTIFIER OFF by default; sales.SalesOrder has an
-- index that requires it ON (Msg 1934). EF/SqlClient sessions (migrations, the
-- main seeder) already run ON — only this script's direct inserts are affected.
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

DECLARE @branchId uniqueidentifier =
    (SELECT TOP 1 Id FROM master_data.Branch WHERE Code = 'BR-01');
DECLARE @uomId uniqueidentifier = (SELECT TOP 1 Id FROM master_data.UnitOfMeasure);
DECLARE @whId uniqueidentifier = (
    SELECT TOP 1 w.Id FROM master_data.Warehouse w
    WHERE w.BranchId = @branchId AND w.IsActive = 1
      AND EXISTS (SELECT 1 FROM master_data.StorageLocation sl
                  WHERE sl.WarehouseId = w.Id AND sl.Type = 'Staging'
                    AND sl.IsActive = 1 AND sl.IsBlocked = 0)
      AND EXISTS (SELECT 1 FROM master_data.StorageLocation sl
                  WHERE sl.WarehouseId = w.Id AND sl.Type = 'Storage'
                    AND sl.IsActive = 1 AND sl.IsBlocked = 0));
DECLARE @stgLoc uniqueidentifier = (
    SELECT TOP 1 Id FROM master_data.StorageLocation
    WHERE WarehouseId = @whId AND Type = 'Staging' AND IsActive = 1 AND IsBlocked = 0);
DECLARE @stoLoc uniqueidentifier = (
    SELECT TOP 1 Id FROM master_data.StorageLocation
    WHERE WarehouseId = @whId AND Type = 'Storage' AND IsActive = 1 AND IsBlocked = 0);

IF @branchId IS NULL OR @uomId IS NULL OR @whId IS NULL OR @stgLoc IS NULL OR @stoLoc IS NULL
BEGIN
    RAISERROR('seed-dispatch-chain: missing Branch/UnitOfMeasure/Warehouse/Staging/Storage master data', 16, 1);
    RETURN;
END

DECLARE @customerId uniqueidentifier = NEWID();
IF NOT EXISTS (SELECT 1 FROM master_data.Customer WHERE Code = 'CUST-PERF')
BEGIN
    INSERT INTO master_data.Customer (Id, Code, Name, Status, CreditLimit, CreatedAt)
    VALUES (@customerId, 'CUST-PERF', 'Perf Dispatch Customer', 'Active', 1000000, SYSDATETIMEOFFSET());
END
ELSE
BEGIN
    SET @customerId = (SELECT Id FROM master_data.Customer WHERE Code = 'CUST-PERF');
END

DECLARE @productId uniqueidentifier = NEWID();
IF NOT EXISTS (SELECT 1 FROM master_data.Product WHERE Code = 'PERF-DISPATCH')
BEGIN
    INSERT INTO master_data.Product
        (Id, Code, Name, CategoryId, BaseUnitOfMeasureId, RequiresInspection,
         ReorderPoint, LeadTimeDays, DefaultPrice, StandardCost, Status, CreatedAt)
    VALUES
        (@productId, 'PERF-DISPATCH', 'Perf Dispatch Product', NULL, @uomId, 0,
         10, 5, 100.00, 25.00, 'Active', SYSDATETIMEOFFSET());
END
ELSE
BEGIN
    SET @productId = (SELECT Id FROM master_data.Product WHERE Code = 'PERF-DISPATCH');
END

-- Shared balances for the chain product (staging holds the picked cache).
-- NOTE: no Version column — inventory.Version exists only via the B3 migration
-- that is NOT on main (the throwaway DB applies main's 49 migrations).
IF NOT EXISTS (SELECT 1 FROM inventory.StockBalance
               WHERE ProductId = @productId AND WarehouseId = @whId AND LocationId = @stgLoc)
    INSERT INTO inventory.StockBalance (ProductId, WarehouseId, LocationId, OnHand, Reserved, CreatedAt)
    VALUES (@productId, @whId, @stgLoc, 5000, 120, SYSDATETIMEOFFSET());

IF NOT EXISTS (SELECT 1 FROM inventory.StockBalance
               WHERE ProductId = @productId AND WarehouseId = @whId AND LocationId = @stoLoc)
    INSERT INTO inventory.StockBalance (ProductId, WarehouseId, LocationId, OnHand, Reserved, CreatedAt)
    VALUES (@productId, @whId, @stoLoc, 5000, 0, SYSDATETIMEOFFSET());

IF NOT EXISTS (SELECT 1 FROM inventory.ProductCost WHERE ProductId = @productId AND WarehouseId = @whId)
    INSERT INTO inventory.ProductCost (ProductId, WarehouseId, AvgCost, QtyOnHand, CreatedAt)
    VALUES (@productId, @whId, 25.00, 10000, SYSDATETIMEOFFSET());

DECLARE @i int = 1;
DECLARE @qty decimal(18, 4) = 2;
DECLARE @now datetimeoffset = SYSDATETIMEOFFSET();

WHILE @i <= 60
BEGIN
    DECLARE @orderNumber varchar(20) = 'SO-PERF-D' + RIGHT('0000' + CAST(@i AS varchar(10)), 4);
    IF EXISTS (SELECT 1 FROM sales.SalesOrder WHERE OrderNumber = @orderNumber)
    BEGIN
        SET @i += 1;
        CONTINUE;
    END

    DECLARE @soId uniqueidentifier = NEWID();
    DECLARE @soLineId uniqueidentifier = NEWID();
    DECLARE @foId uniqueidentifier = NEWID();

    INSERT INTO sales.SalesOrder
        (Id, OrderNumber, BranchId, CustomerId, Status, CreatedAt, ConfirmedAt, RequestedDelivery)
    VALUES
        (@soId, @orderNumber, @branchId, @customerId, 'In Fulfillment', @now, @now, DATEADD(day, 7, @now));

    INSERT INTO sales.SalesOrderLine
        (Id, SalesOrderId, ProductId, Qty, Unit, UnitPrice, Discount, TaxRate,
         NetAmount, TaxAmount, TotalAmount, WarehouseId)
    VALUES
        (@soLineId, @soId, @productId, @qty, 'EA', 100.00, 0, 0,
         200.00, 0, 200.00, @whId);

    -- Reservation already picked into Staging (post-pick state, INV-024).
    INSERT INTO inventory.Reservation
        (Id, SalesOrderId, SalesOrderLineId, ProductId, WarehouseId, LocationId,
         SellingBranchId, Qty, Status, Priority, CreatedAt,
         ConsumedQty, PickedQty, ShortQty, StagingLocationId)
    VALUES
        (NEWID(), @soId, @soLineId, @productId, @whId, @stoLoc,
         @branchId, @qty, 3, @now, @now,
         0, @qty, 0, @stgLoc);

    INSERT INTO fulfillment.FulfillmentOrder
        (Id, SalesOrderId, BranchId, WarehouseId, Status, RequestedDelivery, CreatedAt)
    VALUES
        (@foId, @soId, @branchId, @whId, 'Packed', DATEADD(day, 7, @now), @now);

    INSERT INTO fulfillment.FulfillmentLine
        (Id, FulfillmentOrderId, SalesOrderLineId, ProductId, WarehouseId, LocationId,
         LocationCode, QtyReserved, QtyPicked, QtyShort)
    VALUES
        (NEWID(), @foId, @soLineId, @productId, @whId, @stoLoc,
         'LOC', @qty, @qty, 0);

    SET @i += 1;
END

SELECT 'chain_orders' AS metric,
       COUNT(*) AS value
FROM fulfillment.FulfillmentOrder
WHERE SalesOrderId IN (SELECT Id FROM sales.SalesOrder WHERE OrderNumber LIKE 'SO-PERF-D%')
  AND Status = 'Packed';
