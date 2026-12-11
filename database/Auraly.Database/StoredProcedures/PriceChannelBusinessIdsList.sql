CREATE PROCEDURE dbo.PriceChannelBusinessIdsList
    @Id UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SELECT target.BusinessId
    FROM dbo.EffectivePriceChannelBusinesses currentBusiness
    JOIN dbo.EffectivePriceChannelBusinesses target ON target.PriceChannelId=currentBusiness.PriceChannelId
    WHERE currentBusiness.PriceChannelId=@Id AND currentBusiness.BusinessId=@BusinessId;
END;
