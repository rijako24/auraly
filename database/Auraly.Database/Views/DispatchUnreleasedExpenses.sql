CREATE VIEW dispatch.UnreleasedExpenses
AS
    SELECT report.BusinessId, report.AcceptedExpenseId AS ExpenseId
    FROM dbo.DispatchExpenses report
    WHERE report.AcceptedExpenseId IS NOT NULL
      AND NOT EXISTS (
        SELECT 1 FROM dbo.DispatchSettlementOperations operation
        WHERE operation.DispatchId=report.DispatchId AND operation.BusinessId=report.BusinessId
      );
