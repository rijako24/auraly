-- Executed in the caller's transaction, together with the requested role.
CREATE PROCEDURE parties.IdentityResolve
    @TenantId uniqueidentifier, @ActorId uniqueidentifier, @Now datetimeoffset(7),
    @PartyType nvarchar(24), @CountryId uniqueidentifier, @IdentificationType nvarchar(16),
    @Identification nvarchar(64), @Normalized nvarchar(64), @Digit nvarchar(4),
    @DisplayName nvarchar(200), @LegalName nvarchar(200),
    @PartyId uniqueidentifier OUTPUT, @Created bit OUTPUT,
    @FirstName nvarchar(100)=NULL, @LastName nvarchar(100)=NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Existing uniqueidentifier;
    SELECT @Existing=PartyId FROM dbo.Parties WITH(UPDLOCK,HOLDLOCK)
    WHERE TenantId=@TenantId AND IdentificationCountryId=@CountryId
      AND IdentificationTypeCode=@IdentificationType AND NormalizedIdentification=@Normalized;
    IF @Existing IS NOT NULL
    BEGIN
        SET @PartyId=@Existing;
        SET @Created=0;
        RETURN;
    END;
    INSERT dbo.Parties(PartyId,TenantId,PartyType,IdentificationCountryId,IdentificationTypeCode,
      Identification,NormalizedIdentification,VerificationDigit,DisplayName,LegalName,FirstName,LastName,
      CompletionStatus,IsActive,CreatedBy,CreatedAt)
    VALUES(@PartyId,@TenantId,@PartyType,@CountryId,@IdentificationType,@Identification,@Normalized,
      @Digit,@DisplayName,@LegalName,@FirstName,@LastName,N'Complete',1,@ActorId,@Now);
    SET @Created=1;
END;
GO
