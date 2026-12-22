
CREATE PROCEDURE payroll.InstitutionsProvision
    @TenantId uniqueidentifier = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- Colombia. EPS/EAS: Ministerio de Salud, listado EPS vigentes, y ADRES,
    -- informe de devoluciones de cotizaciones para el NIT de Cajacopi EPS.
    -- CCF: Supersubsidio, contrastado con listado UGPP de enero de 2026 y
    -- fichas oficiales de CAJASAI, CAFAMAZ, COMFIAR y Comfamiliar Nariño.
    -- AFP/cesantías: Superfinanciera y comprobantes USPEC.
    -- ARL: directorio UGPP y NIT publicados en SECOP/estados financieros públicos.
    -- SENA e ICBF: desagregación PILA publicada por MinHacienda.
    DECLARE @Defaults TABLE
    (
        Kind nvarchar(16) NOT NULL,Nit nvarchar(9) NOT NULL,Dv nvarchar(1) NOT NULL,Name nvarchar(160) NOT NULL,
        PRIMARY KEY(Kind,Nit)
    );
    INSERT @Defaults VALUES
      (N'Compensation',N'860007336',N'1',N'Caja Colombiana de Subsidio Familiar – COLSUBSIDIO'),
      (N'Compensation',N'890900841',N'9',N'Caja de Compensación Familiar de Antioquia – COMFAMA'),
      (N'Compensation',N'890102002',N'2',N'Caja de Compensación Familiar de Barranquilla – COMBARRANQUILLA'),
      (N'Compensation',N'891800213',N'8',N'Caja de Compensación Familiar de Boyacá – COMFABOY'),
      (N'Compensation',N'890480023',N'7',N'Caja de Compensación Familiar de Fenalco – ANDI – COMFENALCO CARTAGENA'),
      (N'Compensation',N'890700148',N'4',N'Caja de Compensación Familiar de Fenalco del Tolima – COMFENALCO'),
      (N'Compensation',N'892115006',N'5',N'Caja de Compensación Familiar de La Guajira – COMFAGUAJIRA'),
      (N'Compensation',N'891480000',N'1',N'Caja de Compensación Familiar de Risaralda – COMFAMILIAR RISARALDA'),
      (N'Compensation',N'891190047',N'2',N'Caja de Compensación Familiar del Caquetá – COMFACA'),
      (N'Compensation',N'860013570',N'3',N'Caja de Compensación Familiar – CAFAM'),
      (N'Compensation',N'890102044',N'1',N'Caja de Compensación Familiar – CAJACOPI ATLÁNTICO'),
      (N'Compensation',N'890101994',N'9',N'Caja de Compensación Familiar – COMFAMILIAR ATLÁNTICO'),
      (N'Compensation',N'890900842',N'6',N'Caja de Compensación Familiar – COMFENALCO ANTIOQUIA'),
      (N'Compensation',N'892000146',N'3',N'Caja de Compensación Familiar – COFREM'),
      (N'Compensation',N'860066942',N'7',N'Caja de Compensación Familiar – COMPENSAR'),
      (N'Compensation',N'890201578',N'7',N'Caja de Compensación Familiar – COMFENALCO SANTANDER'),
      (N'Compensation',N'890806490',N'5',N'Caja de Compensación Familiar – CONFA'),
      (N'Compensation',N'800231969',N'4',N'Caja de Compensación Familiar Campesina – COMCAJA'),
      (N'Compensation',N'800219488',N'4',N'Caja de Compensación Familiar de Arauca – COMFIAR'),
      (N'Compensation',N'890270275',N'5',N'Caja de Compensación Familiar de Barrancabermeja – CAFABA'),
      (N'Compensation',N'890480110',N'1',N'Caja de Compensación Familiar de Cartagena y Bolívar – COMFAMILIAR'),
      (N'Compensation',N'860045904',N'7',N'Caja de Compensación Familiar de Cundinamarca – COMFACUNDI'),
      (N'Compensation',N'891080005',N'1',N'Caja de Compensación Familiar de Córdoba – COMFACOR'),
      (N'Compensation',N'890000381',N'0',N'Caja de Compensación Familiar de Fenalco Quindío – COMFENALCO QUINDÍO'),
      (N'Compensation',N'891280008',N'1',N'Caja de Compensación Familiar de Nariño – COMFAMILIAR'),
      (N'Compensation',N'892400320',N'5',N'Caja de Compensación Familiar de San Andrés y Providencia – CAJASAI'),
      (N'Compensation',N'892200015',N'5',N'Caja de Compensación Familiar de Sucre – COMFASUCRE'),
      (N'Compensation',N'800003122',N'6',N'Caja de Compensación Familiar del Amazonas – CAFAMAZ'),
      (N'Compensation',N'844003392',N'8',N'Caja de Compensación Familiar del Casanare – COMFACASANARE'),
      (N'Compensation',N'891500182',N'0',N'Caja de Compensación Familiar del Cauca – COMFACAUCA'),
      (N'Compensation',N'892399989',N'8',N'Caja de Compensación Familiar del Cesar – COMFACESAR'),
      (N'Compensation',N'891600091',N'8',N'Caja de Compensación Familiar del Chocó – COMFACHOCÓ'),
      (N'Compensation',N'891180008',N'2',N'Caja de Compensación Familiar del Huila – COMFAMILIAR'),
      (N'Compensation',N'891780093',N'3',N'Caja de Compensación Familiar del Magdalena – CAJAMAG'),
      (N'Compensation',N'890500516',N'3',N'Caja de Compensación Familiar del Norte de Santander – COMFANORTE'),
      (N'Compensation',N'890500675',N'6',N'Caja de Compensación Familiar del Oriente Colombiano – COMFAORIENTE'),
      (N'Compensation',N'891200337',N'8',N'Caja de Compensación Familiar del Putumayo – COMFAMILIAR PUTUMAYO'),
      (N'Compensation',N'890704737',N'0',N'Caja de Compensación Familiar del Sur del Tolima – CAFASUR'),
      (N'Compensation',N'800211025',N'1',N'Caja de Compensación Familiar del Tolima – COMFATOLIMA'),
      (N'Compensation',N'890303093',N'5',N'Caja de Compensación Familiar del Valle del Cauca – COMFENALCO VALLE DELAGENTE'),
      (N'Compensation',N'890303208',N'5',N'Caja de Compensación Familiar del Valle del Cauca Comfamiliar Andi – COMFANDI'),
      (N'Compensation',N'890200106',N'1',N'Caja Santandereana de Subsidio Familiar – CAJASAN'),
      (N'Health',N'900226715',N'3',N'Coosalud EPS'),
      (N'Health',N'900156264',N'2',N'Nueva EPS'),
      (N'Health',N'806008394',N'7',N'Mutual Ser EPS'),
      (N'Health',N'900914254',N'1',N'Salud Mía EPS'),
      (N'Health',N'830113831',N'0',N'Aliansalud EPS'),
      (N'Health',N'800130907',N'4',N'Salud Total EPS'),
      (N'Health',N'800251440',N'6',N'EPS Sanitas'),
      (N'Health',N'800088702',N'2',N'EPS Sura'),
      (N'Health',N'830003564',N'7',N'Famisanar EPS'),
      (N'Health',N'805001157',N'2',N'Servicio Occidental de Salud EPS'),
      (N'Health',N'890303093',N'5',N'Comfenalco Valle'),
      (N'Health',N'860066942',N'7',N'Compensar'),
      (N'Health',N'890904996',N'1',N'Empresas Públicas de Medellín'),
      (N'Health',N'800112806',N'2',N'Fondo de Pasivo Social de Ferrocarriles Nacionales'),
      (N'Health',N'901543211',N'6',N'Cajacopi EPS'),
      (N'Health',N'891856000',N'7',N'Capresoca EPS'),
      (N'Health',N'891600091',N'8',N'Comfachocó'),
      (N'Health',N'890500675',N'6',N'Comfaoriente'),
      (N'Health',N'901543761',N'5',N'EPS Familiar de Colombia'),
      (N'Health',N'900935126',N'7',N'Asmet Salud EPS'),
      (N'Health',N'901021565',N'8',N'Emssanar EPS'),
      (N'Health',N'900298372',N'9',N'Capital Salud EPS'),
      (N'Health',N'900604350',N'0',N'Savia Salud EPS'),
      (N'Health',N'824001398',N'1',N'Dusakawi EPSI'),
      (N'Health',N'817001773',N'3',N'Asociación Indígena del Cauca EPSI'),
      (N'Health',N'839000495',N'6',N'Anas Wayuu EPSI'),
      (N'Health',N'837000084',N'5',N'Mallamas EPSI'),
      (N'Health',N'809008362',N'2',N'Pijaos Salud EPSI'),
      (N'Pension',N'800227940',N'6',N'Colfondos Pensiones y Cesantías'),
      (N'Pension',N'800224808',N'8',N'Porvenir Pensiones y Cesantías'),
      (N'Pension',N'800229739',N'0',N'Protección Pensiones y Cesantías'),
      (N'Pension',N'800253055',N'2',N'Skandia Pensiones y Cesantías'),
      (N'Pension',N'900336004',N'7',N'Colpensiones'),
      (N'Pension',N'860007379',N'8',N'Caja de Auxilios y Prestaciones de ACDAC – CAXDAC'),
      (N'Pension',N'899999734',N'7',N'Fondo de Previsión Social del Congreso – FONPRECON'),
      (N'Severance',N'800227940',N'6',N'Colfondos Pensiones y Cesantías'),
      (N'Severance',N'800224808',N'8',N'Porvenir Pensiones y Cesantías'),
      (N'Severance',N'800229739',N'0',N'Protección Pensiones y Cesantías'),
      (N'Severance',N'800253055',N'2',N'Skandia Pensiones y Cesantías'),
      (N'Risk',N'860002183',N'9',N'AXA Colpatria Seguros de Vida'),
      (N'Risk',N'860011153',N'6',N'Positiva Compañía de Seguros'),
      (N'Risk',N'890903790',N'5',N'Seguros de Vida Suramericana'),
      (N'Risk',N'860002503',N'2',N'Compañía de Seguros Bolívar'),
      (N'Risk',N'800226175',N'3',N'Colmena Seguros de Vida'),
      (N'Risk',N'830008686',N'1',N'La Equidad Seguros de Vida'),
      (N'Risk',N'860503617',N'3',N'Seguros de Vida Alfa'),
      (N'Risk',N'830054904',N'6',N'Mapfre Colombia Vida Seguros'),
      (N'Risk',N'860022137',N'5',N'Compañía de Seguros de Vida Aurora'),
      (N'Risk',N'901469580',N'2',N'Compañía de Seguros Colsanitas'),
      (N'Parafiscal',N'899999239',N'2',N'Instituto Colombiano de Bienestar Familiar'),
      (N'Parafiscal',N'899999034',N'1',N'Servicio Nacional de Aprendizaje');

    DECLARE @Targets TABLE(TenantId uniqueidentifier PRIMARY KEY,CountryId uniqueidentifier NOT NULL);
    INSERT @Targets
    SELECT legal.TenantId,legal.CountryId FROM dbo.TenantLegalProfiles legal
    JOIN dbo.Tenants tenant ON tenant.TenantId=legal.TenantId AND tenant.IsActive=1
    JOIN dbo.Countries country ON country.CountryId=legal.CountryId AND country.Code=N'CO' AND country.IsActive=1
    WHERE @TenantId IS NULL OR legal.TenantId=@TenantId;

    DECLARE @OwnTransaction bit=CASE WHEN @@TRANCOUNT=0 THEN 1 ELSE 0 END;
    IF @OwnTransaction=1 BEGIN TRANSACTION;
    DECLARE @Now datetimeoffset(7)=SYSUTCDATETIME();

    -- One identity per NIT, with preference for the compensation fund's legal name when
    -- the same organization appears in two catalogues.
    WITH Ranked AS
    (
        SELECT Nit,Dv,Name,ROW_NUMBER() OVER(PARTITION BY Nit ORDER BY Kind) RowNumber FROM @Defaults
    )
    INSERT dbo.Parties(PartyId,TenantId,PartyType,IdentificationCountryId,IdentificationTypeCode,
        Identification,NormalizedIdentification,VerificationDigit,DisplayName,LegalName,CompletionStatus,IsActive,CreatedAt)
    SELECT NEWID(),target.TenantId,N'Organization',target.CountryId,N'NIT',
        entry.Nit,entry.Nit,entry.Dv,entry.Name,entry.Name,N'Complete',1,@Now
    FROM @Targets target CROSS JOIN Ranked entry
    WHERE entry.RowNumber=1 AND NOT EXISTS(
        SELECT 1 FROM dbo.Parties existing WITH(UPDLOCK,HOLDLOCK)
        WHERE existing.TenantId=target.TenantId AND existing.IdentificationCountryId=target.CountryId
          AND existing.IdentificationTypeCode=N'NIT' AND existing.NormalizedIdentification=entry.Nit);

    -- Parafiscales SENA/ICBF son terceros del perfil contable, sin afiliación
    -- contractual. Preserva nombres, roles y estados de entidades existentes.
    INSERT payroll.Institutions(TenantId,Kind,PartyId,IsActive,UpdatedAt)
    SELECT target.TenantId,entry.Kind,party.PartyId,party.IsActive,@Now
    FROM @Targets target CROSS JOIN @Defaults entry
    JOIN dbo.Parties party ON party.TenantId=target.TenantId AND party.IdentificationCountryId=target.CountryId
      AND party.IdentificationTypeCode=N'NIT' AND party.NormalizedIdentification=entry.Nit AND party.PartyType=N'Organization'
    WHERE entry.Kind<>N'Parafiscal' AND NOT EXISTS(
        SELECT 1 FROM payroll.Institutions existing WITH(UPDLOCK,HOLDLOCK)
        WHERE existing.TenantId=target.TenantId AND existing.Kind=entry.Kind AND existing.PartyId=party.PartyId);
    IF @OwnTransaction=1 COMMIT TRANSACTION;
END;
GO
