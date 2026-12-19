"use client";

import { useState } from "react";
import { useMutation } from "@tanstack/react-query";
import { toast } from "sonner";
import { accountingApi, type AccountingAccount, type CreateAccount } from "@/services/api/accounting";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";

export function AccountEditor({ tenantId, account, types, typesLoading, typesError, onRetryTypes, onClose, onSaved }: {
  tenantId: string; account: AccountingAccount | null; types: Array<{code:string;label:string}>;
  typesLoading: boolean; typesError: Error | null; onRetryTypes: () => void;
  onClose: () => void; onSaved: (account: AccountingAccount, created: boolean) => Promise<void>;
}) {
  const [accountId] = useState(() => crypto.randomUUID());
  const [code, setCode] = useState(account?.code ?? ""), [name, setName] = useState(account?.name ?? "");
  const [type, setType] = useState(account?.accountType ?? ""), [party, setParty] = useState(account?.requiresParty ?? false);
  const [properties, setProperties] = useState<Pick<NonNullable<AccountingAccount["semantics"]>, "balanceSide"> | null>(account?.semantics ?? null);
  const locked = account?.configurationLocked ?? false;
  const allowsPosting = account?.allowsPosting ?? (code.length >= 6);
  const balances = useReferenceOptions("accounting-balance-side");
  const [purchaseCost, setPurchaseCost] = useState(account?.semantics?.financialFunction === "UnallocatedPurchaseCost");
  const canDistribute = allowsPosting && type === "Asset" && properties?.balanceSide === "Debit" &&
    (!account?.semantics || ["General", "UnallocatedPurchaseCost"].includes(account.semantics.financialFunction));
  const original = account?.semantics;
  const [opensPayable, setOpensPayable] = useState(account?.opensSupplierPayable ?? false);
  const canOpenPayable = allowsPosting && type === "Liability" && properties?.balanceSide !== "Debit" &&
    (!original || original.financialFunction === "General" || original.financialFunction === "Payable");
  const propertiesChanged = !locked && (properties?.balanceSide !== original?.balanceSide || purchaseCost !== (original?.financialFunction === "UnallocatedPurchaseCost"));
  const details: NonNullable<CreateAccount["semantics"]> = {
    balanceSide: properties?.balanceSide ?? "",
    ...(canDistribute && purchaseCost ? { financialFunction: "UnallocatedPurchaseCost" } :
      original?.financialFunction === "UnallocatedPurchaseCost" ? { financialFunction: "General" } : {}),
  };
  const setProperty = (value: Partial<NonNullable<typeof properties>>) => setProperties(current => ({
    balanceSide: "", ...current, ...value,
  }));
  const codeLocked = account && (locked || !allowsPosting || !account.isActive ||
    (original && original.financialFunction !== "General"));
  const route = [1, 2, 4, 6].filter(size => size < code.length).map(size => code.slice(0, size));
  const save = useMutation({
    mutationFn: () => account
      ? accountingApi.updateAccount(account.accountId, { name: name.trim(), requiresParty: party, rowVersion: account.rowVersion ?? "",
          ...(code !== account.code ? { code } : {}),
          ...(canOpenPayable || account.opensSupplierPayable ? { opensSupplierPayable: canOpenPayable && opensPayable } : {}),
          ...(propertiesChanged ? { semantics: details } : {}) })
      : accountingApi.createAccount({ accountId, tenantId, code, name: name.trim(), accountType: type,
          allowsPosting, requiresParty: allowsPosting && party, opensSupplierPayable: canOpenPayable && opensPayable, semantics: details }),
    onSuccess: value => onSaved(value, !account), onError: error => toast.error(error.message),
  });
  const failed = balances.isError ? balances : null;
  const loading = balances.isPending;
  const configurationDisabled = locked || save.isPending;
  const validatesProperties = !account || propertiesChanged;
  const propertiesUnavailable = loading || !!failed;
  const incomplete = !properties?.balanceSide;
  const canSave = !save.isPending && !!code && code.length !== 3 && code.length !== 5 && !!name.trim() && !!type && (!account || !!account.rowVersion) &&
    (!validatesProperties || (!incomplete && !propertiesUnavailable));
  return <Dialog open onOpenChange={open => { if (!open && !save.isPending) onClose(); }}>
    <DialogContent className="max-h-[90dvh] overflow-y-auto sm:max-w-2xl">
      <DialogHeader><DialogTitle>{account ? "Editar cuenta PUC" : "Nueva cuenta PUC"}</DialogTitle>
        <DialogDescription>La cuenta pertenece a la empresa y se comparte entre todas sus sedes. Define el auxiliar con tu propia numeración.</DialogDescription></DialogHeader>
      <form className="space-y-4" onSubmit={event => { event.preventDefault(); if (canSave) save.mutate(); }}>
        <div className="space-y-2"><Label htmlFor="puc-code">Código PUC</Label><Input id="puc-code" value={code} maxLength={32} inputMode="numeric" disabled={!!codeLocked || save.isPending}
          onChange={event => setCode(event.target.value.replace(/\D/g, ""))} required/>
          {route.length > 0 && <p className="break-all text-xs text-muted-foreground">Niveles básicos · {[...route, code].join(" › ")}</p>}
          {codeLocked && !locked && <p className="text-xs text-muted-foreground">{!allowsPosting ? "Código de resumen." :
            !account.isActive ? "Cuenta inactiva." : "Código reservado para un uso contable."}</p>}</div>
        <div className="space-y-2"><Label htmlFor="puc-name">Nombre</Label><Input id="puc-name" value={name} maxLength={200} disabled={save.isPending} onChange={event => setName(event.target.value)} required autoFocus={!!account}/></div>
        <div className="space-y-2"><Label htmlFor="puc-type">Tipo de cuenta</Label><Select value={type} disabled={!!account || save.isPending || typesLoading} onValueChange={nextType => { setType(nextType); setPurchaseCost(false); setOpensPayable(false); }}><SelectTrigger id="puc-type"><SelectValue placeholder="Seleccionar tipo"/></SelectTrigger><SelectContent>{types.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select>
          {typesError && <div role="alert"><p>{typesError.message}</p><Button type="button" variant="outline" onClick={onRetryTypes}>Reintentar tipos de cuenta</Button></div>}
          {!typesLoading && !typesError && types.length === 0 && <p>No hay tipos de cuenta activos.</p>}
        </div>
        {canOpenPayable && <div className="rounded-xl border p-3">
          <label className="flex items-center gap-2 text-sm font-medium">
            <Checkbox checked={opensPayable} disabled={save.isPending || account?.isActive === false}
              onCheckedChange={checked => setOpensPayable(checked === true)} />
            Genera cuenta por pagar al proveedor
          </label>
          <p className="mt-1 pl-6 text-xs text-muted-foreground">Al acreditar este auxiliar en un comprobante manual, se usará el proveedor de la partida y su plazo de pago. El comprobante será el soporte.</p>
          {original?.financialFunction === "Payable" && <p className="mt-1 pl-6 text-xs text-muted-foreground">Este auxiliar ya maneja cartera. Al marcarlo, el comprobante completa el vencimiento y la referencia.</p>}
        </div>}
        <div><label className="flex items-center gap-2 text-sm"><Checkbox checked={allowsPosting && party} disabled={!allowsPosting || save.isPending} onCheckedChange={checked => setParty(checked === true)}/>Exigir tercero en cada partida</label>
          <p className="mt-1 text-xs text-muted-foreground">La opción se aplica a los movimientos de la cuenta. Es obligatoria para cuentas por cobrar, por pagar y de anticipos.</p></div>
        {locked && <p className="text-sm text-muted-foreground">Esta cuenta ya fue utilizada. Se conservan el código, la naturaleza y los vínculos registrados.</p>}
        {loading ? <p>Cargando propiedades contables…</p> : failed ? <div role="alert"><p>{failed.error.message}</p><Button type="button" variant="outline" onClick={() => void failed.refetch()}>Reintentar</Button></div> : <>
          <div className="space-y-2"><Label htmlFor="puc-balance">Naturaleza del saldo</Label><Select value={properties?.balanceSide ?? ""} disabled={configurationDisabled} onValueChange={balanceSide => { setProperty({ balanceSide }); if (balanceSide !== "Debit") setPurchaseCost(false); }}><SelectTrigger id="puc-balance"><SelectValue placeholder="Débito o crédito"/></SelectTrigger><SelectContent>{balances.data?.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select></div>
          {canDistribute && <label className="flex items-center gap-2 text-sm">
            <Checkbox checked={purchaseCost} disabled={configurationDisabled} onCheckedChange={checked => setPurchaseCost(checked === true)}/>
            Costos de compra por distribuir
          </label>}
        </>}
        {save.isError && <p role="alert" className="text-sm text-destructive">{save.error.message}</p>}
        <DialogFooter><Button type="button" variant="outline" disabled={save.isPending} onClick={onClose}>Cancelar</Button><Button disabled={!canSave}>{save.isPending ? "Guardando…" : account ? "Guardar cambios" : "Crear cuenta"}</Button></DialogFooter>
      </form>
    </DialogContent>
  </Dialog>;
}
