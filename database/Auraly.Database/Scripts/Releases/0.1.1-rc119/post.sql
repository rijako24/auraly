DECLARE @ContributionLedger nvarchar(max)=OBJECT_DEFINITION(OBJECT_ID(N'payroll.ContributionLedger'));
IF @ContributionLedger IS NULL
    OR CHARINDEX(N'WHEN fact.ConceptIndex>=0',@ContributionLedger)=0
    OR CHARINDEX(N'WHEN fact.EmployeeIndex>=0',@ContributionLedger)=0
    THROW 51000,N'El libro de aportes debe admitir fuentes históricas con índices ausentes.',1;
