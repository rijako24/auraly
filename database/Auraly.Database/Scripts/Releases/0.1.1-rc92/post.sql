-- Create the dispatch role for existing companies through the same procedure
-- used for new tenants. Existing roles and user assignments are preserved.
EXEC dbo.DispatchRoleEnsure;
GO
