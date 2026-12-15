import { useId, useState } from "react";
import { Printer } from "lucide-react";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { dispatchesApi } from "@/services/api/dispatches";
import { tenantsApi } from "@/services/api/tenants";
import { closePrintPreview, loadDispatchSaleReceipts, openHalfLetterPrintPreview, recordDispatchSaleReprints,
  renderReceiptsHalfLetter, renderReceiptsReceipt } from "@/services/pos/online-pos-client";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { printPosHtmlDocument } from "@/services/pos/pos-browser-print";
import { loadBrowserPrinterConfiguration, type PosPrintTemplateFormat } from "@/services/pos/pos-edge-client";

type DispatchPrintDocument = "sales" | "closure" | "settlement";

export function DispatchPrintButton({ dispatchId, administrative = false, finalAvailable = false,
  closureAvailable = true, salesAvailable = false, sale }: {
  dispatchId: string; administrative?: boolean; finalAvailable?: boolean;
  closureAvailable?: boolean; salesAvailable?: boolean; sale?: {id: string; number: string};
}) {
  const business = useBusinessContextStore(state => state.businesses.find(item => item.businessId === state.selectedBusinessId));
  const defaultDocument: DispatchPrintDocument = finalAvailable ? "settlement" : closureAvailable ? "closure" : "sales";
  const documents = [
    { value: "sales", label: "Todas las facturas y comprobantes", available: salesAvailable },
    { value: "closure", label: "Cierre del transportador", available: closureAvailable },
    { value: "settlement", label: "Liquidación definitiva", available: finalAvailable },
  ] as const;
  const availableDocuments = documents.filter(option => option.available);
  const chooseDocument = !sale && availableDocuments.length > 1;
  const documentGroup = useId();
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [format, setFormat] = useState<PosPrintTemplateFormat>("Receipt");
  const [document, setDocument] = useState<DispatchPrintDocument>(defaultDocument);
  const print = async () => {
    setBusy(true);
    const printingSales = Boolean(sale) || document === "sales";
    const preview = printingSales ? openHalfLetterPrintPreview() : null;
    try {
      const config = loadBrowserPrinterConfiguration();
      if (printingSales) {
        if (!business || !preview) throw new Error("Selecciona una sede y permite la vista previa de impresión.");
        const context = {businessId: business.businessId, businessName: business.name};
        const [receipts] = await Promise.all([
          loadDispatchSaleReceipts(context, dispatchId, sale?.id),
          tenantsApi.preparePrintBrandingForWorkspaceEntry(),
        ]);
        if (!receipts.length) throw new Error("No están disponibles todos los documentos solicitados para reimpresión.");
        if (format === "Receipt") await renderReceiptsReceipt(preview, receipts, context, config.receiptPaperWidthMillimeters);
        else await renderReceiptsHalfLetter(preview, receipts, context, format);
        try {
          await recordDispatchSaleReprints(context, dispatchId, receipts.map(receipt => receipt.documentId));
        } catch {
          toast.error("La impresión se abrió, pero no fue posible registrar su auditoría.");
        }
      } else {
        const result = await dispatchesApi.closureReceipt(dispatchId, {
          format, paperWidthMillimeters: config.receiptPaperWidthMillimeters === 58 ? 58 : 80,
          administrative, finalSettlement: document === "settlement",
        });
        await printPosHtmlDocument(result.html, "No fue posible abrir la impresión.");
      }
      setOpen(false);
    } catch (error) {
      closePrintPreview(preview);
      toast.error(error instanceof Error ? error.message : "No fue posible preparar la impresión.");
    } finally {
      setBusy(false);
    }
  };

  return <>
    <Button size={sale ? "icon" : "sm"} variant={sale ? "ghost" : "outline"}
      aria-label={sale ? `Reimprimir ${sale.number}` : undefined} onClick={() => {
        setDocument(defaultDocument);
        setOpen(true);
      }}><Printer className={sale ? "size-4" : "mr-2 size-4"}/>{!sale && (finalAvailable || salesAvailable ? "Imprimir" : "Imprimir cierre")}</Button>
    <Dialog open={open} onOpenChange={next => { if (!busy) setOpen(next); }}>
      <DialogContent className="max-h-[calc(100dvh-1rem)] w-[calc(100%-1rem)] max-w-sm overflow-y-auto">
        <DialogHeader><DialogTitle>{sale ? `Reimprimir ${sale.number}` : "Imprimir documentos del despacho"}</DialogTitle>
          <DialogDescription>{chooseDocument ? "Elige el documento y el formato de impresión." : "Elige el formato de impresión."}</DialogDescription>
        </DialogHeader>
        {chooseDocument && <fieldset className="grid gap-2" disabled={busy}>
          <legend className="sr-only">Documento a imprimir</legend>
          {availableDocuments.map(option => <label key={option.value}
            className="flex min-h-11 cursor-pointer items-center gap-3 rounded-lg border bg-card px-3 py-2 text-sm font-medium hover:border-primary has-checked:border-primary has-checked:bg-primary/5 has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-ring">
            <input type="radio" className="size-4 shrink-0 accent-primary" name={documentGroup} value={option.value}
              checked={document === option.value} onChange={() => setDocument(option.value)}/>
            {option.label}
          </label>)}
        </fieldset>}
        <Select value={format} onValueChange={value => setFormat(value as PosPrintTemplateFormat)} disabled={busy}>
          <SelectTrigger aria-label="Formato de impresión"><SelectValue/></SelectTrigger>
          <SelectContent>
            <SelectItem value="Receipt">Tirilla</SelectItem>
            <SelectItem value="HalfLetter">Media carta</SelectItem>
            <SelectItem value="HalfLegal">Medio oficio</SelectItem>
            <SelectItem value="Letter">Carta</SelectItem>
          </SelectContent>
        </Select>
        <DialogFooter>
          <Button variant="outline" disabled={busy} onClick={() => setOpen(false)}>Cancelar</Button>
          <Button disabled={busy} onClick={() => void print()}>{busy ? "Preparando impresión…" : "Imprimir"}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </>;
}
