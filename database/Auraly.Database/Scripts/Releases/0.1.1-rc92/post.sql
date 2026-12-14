-- Create the dispatch role for existing companies through the same procedure
-- used for new tenants. Existing roles and user assignments are preserved.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
EXEC dbo.DispatchRoleEnsure;
COMMIT TRANSACTION;
GO
