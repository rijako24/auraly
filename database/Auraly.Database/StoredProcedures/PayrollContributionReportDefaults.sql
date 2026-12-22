CREATE PROCEDURE reporting.PayrollContributionReportDefaults
AS
BEGIN
    SET NOCOUNT ON;
    INSERT reporting.PayrollReportDefinitions(Code,Name,Description,DatasetCode,ColumnsJson,SortOrder,IsActive)
    SELECT src.Code,src.Name,src.Description,src.DatasetCode,src.ColumnsJson,src.SortOrder,1
    FROM (VALUES
        (N'contributions-by-institution',N'Aportes por entidad',N'Aportes y retenciones laborales contabilizados por período y entidad.',N'ContributionSummary',
         N'[{"key":"periodStart","label":"Desde","format":"date","align":"left"},{"key":"periodEnd","label":"Hasta","format":"date","align":"left"},{"key":"institution","label":"Entidad","format":"text","align":"left"},{"key":"nit","label":"NIT","format":"text","align":"left"},{"key":"employeeAmount","label":"Trabajador","format":"currency","align":"right"},{"key":"employerAmount","label":"Empresa","format":"currency","align":"right"},{"key":"withholding","label":"Retención laboral","format":"currency","align":"right"},{"key":"total","label":"Total causado","format":"currency","align":"right"}]',100),
        (N'contribution-detail',N'Detalle de aportes por entidad',N'Partidas causadas por entidad, trabajador, concepto y centro de costo.',N'ContributionDetail',
         N'[{"key":"periodStart","label":"Desde","format":"date","align":"left"},{"key":"periodEnd","label":"Hasta","format":"date","align":"left"},{"key":"institution","label":"Entidad","format":"text","align":"left"},{"key":"nit","label":"NIT","format":"text","align":"left"},{"key":"employeeName","label":"Trabajador","format":"text","align":"left"},{"key":"conceptName","label":"Concepto","format":"text","align":"left"},{"key":"costCenterName","label":"Centro de costo","format":"text","align":"left"},{"key":"account","label":"Cuenta","format":"text","align":"left"},{"key":"employeeAmount","label":"Trabajador","format":"currency","align":"right"},{"key":"employerAmount","label":"Empresa","format":"currency","align":"right"},{"key":"withholding","label":"Retención laboral","format":"currency","align":"right"},{"key":"total","label":"Total causado","format":"currency","align":"right"}]',110)
    ) src(Code,Name,Description,DatasetCode,ColumnsJson,SortOrder)
    WHERE NOT EXISTS(SELECT 1 FROM reporting.PayrollReportDefinitions WITH(UPDLOCK,HOLDLOCK) WHERE Code=src.Code);
END;
GO
