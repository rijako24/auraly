-- =============================================================================
-- PostDeployment.sql
--
-- Hook SSDT que se ejecuta despues de publicar el dacpac.
-- Orquesta los seeds idempotentes que dejan la BD lista para ejecutar
-- el motor conversacional determin?stico (extracci?n estructurada).
--
-- Orden:
--   1. Admin user, rol y tenant base
--   2. Configuracion agentic del agente Mimo Bot (AgentType, Agent,
--      PromptSections, KnowledgeSources, link a WhatsApp)
--   3. Los negocios nuevos conservan vacio su catalogo de servicios
--   4. Recursos y empleados de prueba para el negocio dev
--   5. Negocio dev (tenant 2222, attachments y datos base)
--   6. Politica de agendamiento (settings y horarios por dia de la semana)
--
-- Un publish puede registrar permisos globales. Los roles y las asignaciones
-- se inicializan únicamente al crear un tenant y se administran desde Identidad.
-- =============================================================================

:r .\Migrations\MigrateMultitenantStateArchitecture.sql
:r .\Migrations\20261104_ProductCompositionClassification.sql
:r .\Migrations\20261105_FreezePendingSaleCompositions.sql
:r .\Migrations\20260801_CreateFiscalDocumentRoot.sql
:r .\Migrations\MigratePaymentSnapshotAndReservationCustomAttrs.sql
:r .\Migrations\MigrateConversationStateVerifications.sql
:r .\Migrations\MigrateObsoleteReservationStatuses.sql
:r .\Migrations\MigrateConversationLifecycle.sql
:r .\Migrations\MigrateLeadQualification.sql
:r .\Migrations\MigratePaymentSupersession.sql
:r .\Migrations\MigrateFlowStageSnapshots.sql
:r .\Migrations\MigrateDeterministicRuntimeState.sql
:r .\Migrations\MigrateConversationFollowUp.sql
:r .\Migrations\MigrateConversationCurrentStageName.sql
:r .\Migrations\MigrateSchedulingPolicyToSettings.sql
:r .\Migrations\MigrateSchedulingMinimumLeadTime.sql
:r .\Migrations\MigrateBusinessAvailabilityBlocks.sql
:r .\Migrations\MigrateServiceCheckoutTotalPolicy.sql
:r .\Migrations\BackfillDocumentProcessingPayloads.sql
:r .\Migrations\MigrateServiceKeywords.sql
:r .\Migrations\MigrateNullableServiceCategory.sql
:r .\Migrations\MigrateBabySpaPlanPrices2026.sql
:r .\Migrations\MigrateExternalEscalationAttempts.sql
:r .\Migrations\MigrateExternalEscalationOutcomeDeliveries.sql
:r .\Migrations\MigrateAgentTemplatesAndInboundContacts.sql
:r .\Migrations\MigrateOrderCheckoutPayments.sql
:r .\Migrations\MigrateRemoveOrderAssignmentState.sql
:r .\Migrations\MigrateBusinessTimeZone.sql
:r .\Migrations\AlterConversationContextsValueToMax.sql
:r .\Migrations\MigrateSuppliersToParties.sql
:r .\Migrations\RemoveLegacyTriggers.sql
:r .\Migrations\ClassifySystemWarehouses.sql
:r .\Migrations\20260904_CompletePromotionScopeMigration.sql
:r .\Migrations\20260903_BackfillLegacyDamageWarehouses.sql
:r .\Migrations\20260903_AlignWorkSessionOperationalScope.sql
:r .\Migrations\20260903_BackfillDispatchSettlementWorkSessions.sql
:r .\Migrations\AddTenantInventoryCostBasis.sql
:r .\Migrations\BackfillPreparedProductPrices.sql
:r .\Migrations\20260907_NormalizeProductPurchaseTaxTreatment.sql
:r .\Migrations\20260908_AddTargetedPosSynchronization.sql
:r .\Migrations\MigratePricePublicationAuditOrigins.sql
:r .\Migrations\MigrateProductPricePreparations.sql
:r .\Migrations\RemoveLegacyFiscalConfiguration.sql
GO
:r .\Seeds\SeedReferenceOptions.sql
BEGIN TRANSACTION;
EXEC dbo.ProductPurchasePackagesBackfill;
COMMIT TRANSACTION;
GO
:r .\Seeds\SeedAuralyGeography.sql
-- Catálogo global disponible antes de aprovisionar un tenant inicial.
:r .\Seeds\SeedCorePermissions.sql
:r .\Seeds\SeedInvoiceChargePermissions.sql
:r .\Seeds\SeedAccountingPermissions.sql
:r .\Seeds\SeedCatalogPermissions.sql
:r .\Seeds\SeedDispatchPermissions.sql
:r .\Seeds\SeedExpensePermissions.sql
:r .\Seeds\SeedFiscalConfigurationPermissions.sql
:r .\Seeds\SeedInventoryPermissions.sql
:r .\Seeds\SeedOrderPermissions.sql
:r .\Seeds\SeedPayablesPermissions.sql
:r .\Seeds\SeedPartyWorkspacePermissions.sql
:r .\Seeds\SeedPayrollPermissions.sql
:r .\Seeds\SeedPosEnrollmentPermission.sql
:r .\Seeds\SeedPricingPermissions.sql
:r .\Seeds\SeedPurchasingPermissions.sql
:r .\Seeds\SeedReceivablesPermissions.sql
:r .\Seeds\SeedRoutePermissions.sql
:r .\Seeds\SeedSalesReturnPermissions.sql
:r .\Seeds\SeedServiceInvoicePermissions.sql
:r .\Seeds\SeedTaxationPermissions.sql
:r .\Seeds\SeedStandardBusinessPermissions.sql
:r .\Seeds\SeedAuralyPlatformAdministration.sql
:r .\Seeds\SeedPosSupervisionPermissions.sql
:r .\Seeds\SeedPosSynchronizationPermissions.sql
:r .\Seeds\SeedWorkSessionPermissions.sql
:r .\Seeds\SeedRestaurantConfiguration.sql

-- Acceso inicial solo cuando se crea el tenant de demostración correspondiente.
:r .\Seeds\SeedAdminUser.sql
:r .\Seeds\SeedAgentPermissions.sql
:r .\Seeds\SeedSqlAppLoginPermissions.sql
:r .\Seeds\SeedDevBusiness.sql
BEGIN TRANSACTION;
EXEC dbo.DispatchRoleEnsure;
COMMIT TRANSACTION;
GO
:r .\Migrations\20260903_RemoveGlobalServiceDemoSeed.sql
:r .\Migrations\MigrateIniciacionJardinService2026.sql
:r .\Migrations\MigrateBabySpaServiceKeywords2026.sql
:r .\Seeds\SeedPayrollCatalogs.sql
:r .\Seeds\SeedPayrollReports.sql
GO
EXEC reporting.PayrollContributionReportDefaults;
GO
:r .\Seeds\SeedBillingPlans.sql
:r .\Seeds\SeedRadaConcept.sql
:r .\Seeds\SeedAuraly.sql
:r .\Seeds\SeedAuralyBillingConfiguration.sql
:r .\Seeds\SeedTenantCommercialPlans.sql
:r .\Seeds\SeedPlatformBillingSettings.sql
:r .\Seeds\SeedInmobiliariaDemo.sql
:r .\Seeds\SeedLuisPetitBarber.sql
:r .\Seeds\SeedGoogleCalendarIntegrations.sql
:r .\Seeds\SeedBackgroundJobs.sql
:r .\Seeds\SeedSolorzanoBusinessIdentity.sql
:r .\Seeds\SeedBusinessWorkingHours.sql
:r .\Seeds\SeedSolorzanoWorkingHours.sql
:r .\Seeds\SeedAgenticConfiguration.sql
:r .\Seeds\SeedSolorzanoWhatsAppNumber.sql
:r .\Migrations\AllowInformationalProductLinks.sql
:r .\Seeds\SeedRadaConceptWhatsAppNumber.sql
:r .\Seeds\SeedSolorzanoDomicilioAgent.sql
:r .\Seeds\SeedCJDistribuciones.sql
GO
:r .\Seeds\SeedDigitalShop.sql
GO
:r .\Seeds\SeedAndinaSantander.sql
GO
:r .\Seeds\SeedAndinaProductCategories.sql
GO
:r .\Seeds\SeedMedidental.sql
GO
:r .\Seeds\SeedProductCategoriesFromProducts.sql
GO
:r .\Seeds\SeedSystemAgentTemplatesAndInboundContacts.sql
GO
:r .\Seeds\SeedCJPaymentApprovalAgent.sql
GO
-- Historical channel transfers are retired. Publishing must not replay them
-- over channel ownership and credentials subsequently managed in the app.
:r .\Seeds\SeedCJWhatsAppNumber.sql
GO
:r .\Seeds\SeedAlcidesSocarrasDemo.sql
GO
:r .\Migrations\RenameDigitalShopAgentCatalina.sql
GO
:r .\Migrations\BackfillConversationAgents.sql
GO
:r .\Migrations\MigrateAuditAgentTemplates.sql
:r .\Seeds\SeedDefaultResources.sql
:r .\Seeds\SeedWorkshopSchedulesInCatalog.sql
:r .\Seeds\SeedDefaultEmployees.sql
:r .\Seeds\SeedPlanAddOns.sql
:r .\Seeds\CleanupDefaultTestServices.sql
:r .\Seeds\SeedSolorzanoAgentConfiguration.sql
GO
:r .\Migrations\MigrateAgentBotType.sql
GO
:r .\Migrations\BackfillOrderSalesWarehouses.sql
:r .\Migrations\BackfillOrderCommercialAttribution.sql
:r .\Migrations\20260914_BackfillReportingPartySites.sql
:r .\Migrations\20260915_AllowCreditRejectedOrderBatchStatus.sql
:r .\Migrations\20260921_PreserveOrderItemQuantityPrecision.sql
:r .\Migrations\20260922_AddExpensePurchaseEvidenceType.sql
GO


:r .\Seeds\SeedInventoryTransitWarehouses.sql
:r .\Seeds\SeedInventoryReasons.sql
:r .\Seeds\SeedInventoryDocumentSeries.sql
:r .\Seeds\SeedSalesDocumentSeries.sql
:r .\Seeds\SeedProductMerchandisingMasters.sql
:r .\Migrations\ReleaseInvoicedRestaurantAccounts.sql
:r .\Migrations\BackfillRestaurantDailyRotation.sql
:r .\Migrations\MarkUnroutedRestaurantAdditionsDirect.sql
:r .\Migrations\MigrateEmployeesAndUsersToParties.sql
:r .\Seeds\EnsureFinalConsumer.sql
:r .\Migrations\BackfillEngineOwnedSourcesAndReportingJobs.sql
:r .\Migrations\20261121_BackfillReportingSourceReferences.sql
:r .\Seeds\SeedAccountingDefaults.sql
:r .\Migrations\20260928_CorrectDefaultPucMappings.sql
:r .\Migrations\20261115_RetargetHistoricalPostingMappings.sql
:r .\Seeds\SeedAuralyBillingAccounting.sql
:r .\Seeds\SeedComplianceReportDefinitions.sql
:r .\Seeds\SeedDispatchReasons.sql
GO
BEGIN TRANSACTION;
EXEC payroll.InstitutionsProvision;
COMMIT TRANSACTION;
GO
:r .\Migrations\BackfillCanonicalInventoryBalances.sql
:r .\Migrations\BackfillGoodsReceiptFunctionalCurrency.sql
:r .\Migrations\20261002_BackfillPayableSupplierSites.sql
:r .\Migrations\20261022_LinkAccountingSourcesToJobs.sql
:r .\Migrations\20261021_IndexManualVoucherParties.sql
:r .\Migrations\20261021_ProtectUsedAccountConfiguration.sql
:r .\Migrations\20261023_BankAuxiliariesAndAcceptedAccounts.sql
:r .\Migrations\20261126_LinkTransferPaymentBanks.sql
:r .\Migrations\20261023_ManualPaymentSites.sql
:r .\Migrations\20261027_LinkPostedPortfolioOpenings.sql
:r .\Migrations\20261115_LinkHistoricalCustomerCredits.sql
:r .\Migrations\20261116_LinkHistoricalSupplierCredits.sql
:r .\Migrations\20261116_CompleteReviewedMegafruverPaymentCatalog.sql
:r .\Migrations\20261123_RetirePendingCollection.sql
-- The additive preparation is superseded by the common profile bootstrap.
-- Existing forms and their chosen accounts/flags remain untouched.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @PaymentDefaultsNow datetimeoffset(7)=SYSDATETIMEOFFSET();
EXEC dbo.PaymentMethodDefaultsProvision @Now=@PaymentDefaultsNow;
COMMIT TRANSACTION;
:r .\Migrations\20261113_RetireAcceptedAccountConfiguration.sql
:r .\Migrations\ClassifySystemWarehouses.sql
GO
PRINT 'Post-deployment scripts executed successfully.';
