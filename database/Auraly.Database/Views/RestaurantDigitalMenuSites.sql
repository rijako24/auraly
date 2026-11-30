CREATE VIEW [sales].[RestaurantDigitalMenuSites]
AS
SELECT site.BusinessId,site.TenantId,site.PublicCode,
       content.BusinessId AS ContentBusinessId,content.Title,content.Introduction,content.CoverMediaRef,
       CONVERT(bit,CASE WHEN site.IsPublished=1 AND content.IsPublished=1 THEN 1 ELSE 0 END) AS IsPublished,
       CONVERT(bit,CASE WHEN site.MenuSourceBusinessId IS NULL OR site.IsPublished=1 THEN 1 ELSE 0 END) AS IsAssigned,
       content.AcceptPickupOrders,content.AcceptDeliveryOrders,content.RowVersion
FROM sales.RestaurantDigitalMenus site
JOIN sales.RestaurantDigitalMenus content
  ON content.BusinessId=COALESCE(site.MenuSourceBusinessId,site.BusinessId)
 AND content.TenantId=site.TenantId AND content.MenuSourceBusinessId IS NULL;
GO
