IF COL_LENGTH(N'sales.RestaurantCancellationRequests',N'OrderItemId') IS NULL
   OR OBJECT_ID(N'sales.FK_RestaurantCancellationRequests_OrderItem',N'F') IS NULL
   OR OBJECT_ID(N'sales.CK_RestaurantCancellationRequests_Origin',N'C') IS NULL
   OR NOT EXISTS (SELECT 1 FROM sys.indexes
                  WHERE object_id=OBJECT_ID(N'sales.RestaurantCancellationRequests')
                    AND name=N'UX_RestaurantCancellationRequests_OrderItem' AND is_unique=1)
    THROW 51496, N'El esquema de anulación de comandas de pedidos está incompleto.', 1;

IF OBJECT_ID(N'inventory.OrderReservedInventory',N'IF') IS NULL
   OR OBJECT_ID(N'inventory.OrderReservedRecipeVersion',N'IF') IS NULL
    THROW 51496, N'Las consultas de reserva de inventario de pedidos no están instaladas.', 1;
