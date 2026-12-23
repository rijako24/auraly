const documentTypes:Record<string,string>={
  SalesInvoice:"Factura de venta",ServiceInvoice:"Factura de servicios",SalesReceipt:"Documento POS",
  SalesReturn:"Devolución de venta",SalesDebitNote:"Nota débito de venta",GoodsReceipt:"Recepción de compra",
  GoodsReceiptCostDocument:"Factura agregada a la compra",Expense:"Gasto",ExpenseCancellation:"Anulación de gasto",PurchaseReturn:"Devolución a proveedor",
  PayablePayment:"Pago a proveedor",ReceivablePayment:"Abono de cliente",CashReceipt:"Recibo de caja",
  CashDisbursement:"Comprobante de egreso",AccountAdjustment:"Nota contable",AccountingAccountAdjustment:"Nota contable",
  AccountingManualVoucher:"Comprobante manual",ManualAccountingVoucher:"Comprobante manual",
  AccountingOpeningBalance:"Saldo inicial",StockCount:"Conteo de inventario",InventoryAdjustment:"Ajuste de inventario",
  Damage:"Baja de inventario",ProductConversion:"Conversión de producto",WarehouseTransferReceipt:"Recepción de traslado",
  WarehouseTransfer:"Traslado entre bodegas",WorkSessionCashDifference:"Diferencia de caja",WorkSessionClosureReconciliation:"Conciliación de cierre",DispatchCashDifference:"Diferencia de recaudo",WorkSessionClosure:"Cierre de caja",CashMovement:"Movimiento de caja",
  PayrollAccrual:"Causación de nómina",PayrollPayment:"Pago de nómina",PayrollContributionPayment:"Egreso de aportes de nómina",PayrollAdjustment:"Ajuste de nómina",SupplierDebitNote:"Nota débito de proveedor",
  Invoice:"Factura electrónica",CreditNote:"Nota crédito electrónica",DebitNote:"Nota débito electrónica",
  SupportDocument:"Documento soporte electrónico",Payroll:"Nómina electrónica",
};
const accountingStatuses:Record<string,string>={Created:"Borrador por contabilizar",Posted:"Contabilizado",Pending:"Pendiente de contabilización",Processing:"En contabilización",RetryScheduled:"Reintentando ajuste",NeedsIntervention:"Ajuste requiere intervención",DeadLettered:"Ajuste rechazado",CommercialEffectsApplied:"Efecto comercial sin asiento",AccountingPendingConfiguration:"Requiere configuración contable",MissingAccountingJob:"Ausencia contable",AccountingDisabled:"No requiere asiento",Failed:"Error contable",NotRequired:"No requiere asiento"};
const fiscalStatuses:Record<string,string>={SchemaValidationFailed:"Error de validación XML",SignatureFailed:"Error de firma",FiscalIntegrityConflict:"Conflicto de integridad fiscal",MissingMandatoryFiscalData:"Faltan datos fiscales obligatorios",XmlGenerated:"XML generado",Signed:"Firmado",Submitted:"Enviado; pendiente de respuesta",ContingencyPending:"Pendiente por contingencia",LocallyIssuedPendingSync:"Emitido; pendiente de sincronización",Draft:"Borrador",Pending:"Pendiente",AwaitingManualSubmission:"Listo para enviar a la DIAN",PendingGeneration:"Pendiente de generación",PendingSubmission:"Pendiente de envío",PendingDianResult:"En proceso en la DIAN",RetryScheduled:"Reintento programado",PermanentFailure:"Error fiscal",Queued:"En cola",Processing:"En proceso",Accepted:"Aceptado por la DIAN",DianAccepted:"Aceptado por la DIAN",Rejected:"Rechazado por la DIAN",DianRejected:"Rechazado por la DIAN",Failed:"Error fiscal",NotRequired:"No requiere envío fiscal",Issued:"Emitido",Voided:"Anulado",Validated:"Validado",Sent:"Enviado",Received:"Recibido",BlockedByQuota:"Bloqueado por cupo"};
const businessStatuses:Record<string,string>={Draft:"Borrador",Accepted:"Aceptado",Pending:"Pendiente",Processing:"En proceso",Processed:"Procesado",CancellationPending:"Anulación pendiente",Confirmed:"Confirmado",Approved:"Aprobado",Calculated:"Calculado",Posted:"Contabilizado",Paid:"Pagado",PartiallyPaid:"Pago parcial",Open:"Abierto",Closed:"Cerrado",Active:"Activo",Inactive:"Inactivo",Retired:"Retirado",Ready:"Listo",Blocked:"Bloqueado",Reopened:"Reabierto",Cancelled:"Cancelado",Completed:"Completado"};

export function accountingDocumentTypeLabel(value:string|null|undefined){return value?documentTypes[value]??humanize(value):"Documento"}
export function accountingStatusLabel(value:string|null|undefined){return value?accountingStatuses[value]??humanize(value):"Sin estado"}
export function isAccountingPostingPending(status?: string | null) {
  return status === "Pending" || status === "Processing" || status === "RetryScheduled";
}
export function canRetryAccountingPosting(status: string | null | undefined, error?: string | null) {
  return status === "AccountingPendingConfiguration" || status === "MissingAccountingJob" ||
    status === "NeedsIntervention" || status === "DeadLettered" || status === "Failed" ||
    (status === "Pending" && Boolean(error));
}
export function accountingReversalStatusLabel(documentId:string|null|undefined,status:string|null|undefined,isCorrection=false,showCorrectionDetails=true){
  if(!documentId)return null;
  if(isCorrection&&!showCorrectionDetails)return accountingStatusLabel(status==null||status==="Accepted"?"Pending":status);
  if(status==="Posted")return isCorrection ? "Corregido" : "Anulado";
  const action = isCorrection ? "Corrección" : "Anulación";
  if(status==="AccountingPendingConfiguration")return `${action} pendiente de configuración`;
  if(status==="NeedsIntervention"||status==="DeadLettered"||status==="Failed")return `${action} requiere revisión`;
  return `${action} en proceso`;
}
export function fiscalStatusLabel(value:string|null|undefined){return value?fiscalStatuses[value]??humanize(value):"Sin envío fiscal"}
export function businessStatusLabel(value:string|null|undefined){return value?businessStatuses[value]??humanize(value):"Sin estado"}
export function humanize(value:string){return value.replace(/([a-záéíóúñ])([A-ZÁÉÍÓÚÑ])/g,"$1 $2").replace(/[_-]+/g," ").replace(/^./,letter=>letter.toLocaleUpperCase("es-CO"))}
