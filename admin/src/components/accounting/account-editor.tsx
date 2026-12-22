"use client";

import { useState } from "react";
import { useMutation } from "@tanstack/react-query";
import { toast } from "sonner";
import { accountingApi, type AccountingAccount, type BankAccountOption, type CreateAccount } from "@/services/api/accounting";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { PagedEntitySelect } from "@/components/forms/paged-entity-select";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";

const debitFunctions = ["Receivable", "SupplierAdvance", "Cash", "Bank", "CardClearing", "UnallocatedPurchaseCost"];
const creditFunctions = ["Payable", "CustomerAdvance", "CreditCardLiability"];
const portfolio = ["Payable", "Receivable", "SupplierAdvance", "CustomerAdvance"];
const guidance: Record<string, string> = {
  Payable: "Al acreditar el auxiliar, el comprobante puede abrir una obligación con el proveedor y completar su vencimiento.",
  Receivable: "Al debitar el auxiliar, el comprobante puede abrir una cuenta por cobrar.",
  SupplierAdvance: "El débito puede abrir un anticipo al proveedor.",
  CustomerAdvance: "El crédito puede abrir un anticipo del tercero.",
  Bank: "Vincula el auxiliar con la cuenta bancaria donde se registran los movimientos.",
  UnallocatedPurchaseCost: "Identifica costos que se pueden distribuir en una compra.",
};

export function AccountEditor({ tenantId, account, types, typesLoading, typesError, onRetryTypes, onClose, onSaved }: {
  tenantId: string; account: AccountingAccount | null; types: Array<{code:string;label:string}>;
  typesLoading: boolean; typesError: Error | null; onRetryTypes: () => void;
  onClose: () => void; onSaved: (account: AccountingAccount, created: boolean) => Promise<void>;
}) {
  const [accountId] = useState(() => crypto.randomUUID());
  const [code, setCode] = useState(account?.code ?? ""), [name, setName] = useState(account?.name ?? "");
  const [type, setType] = useState(account?.accountType ?? ""), [party, setParty] = useState(account?.requiresParty ?? false);
  const original = account?.semantics;
  const [balanceSide, setBalanceSide] = useState(original?.balanceSide ?? "");
  const [financialFunction, setFinancialFunction] = useState(original?.financialFunction ?? "General");
  const [bankId, setBankId] = useState(original?.bankAccountId ?? "");
  const [paymentMethodId, setPaymentMethodId] = useState(original?.paymentMethodOptionId ?? "");
  const [pickedBank, setPickedBank] = useState<BankAccountOption | null>(null);
  const locked = account?.configurationLocked ?? false;
  const allowsPosting = account?.allowsPosting ?? (code.length >= 6);
  const balances = useReferenceOptions("accounting-balance-side");
  const functions = useReferenceOptions("accounting-financial-function");
  const functionCode = allowsPosting ? financialFunction : "General";
  const available = type === "Asset" && balanceSide === "Debit" ? debitFunctions :
    type === "Liability" && balanceSide === "Credit" ? creditFunctions : [];
  const canEnablePortfolio = locked && (!original || original.financialFunction === "General") && available.some(item => portfolio.includes(item));
  const eligible = canEnablePortfolio ? available.filter(item => portfolio.includes(item)) : available;
  const requiresBank = ["Bank", "CreditCardLiability"].includes(functionCode);
  const hasBankDimension = requiresBank || functionCode === "CardClearing";
  const effectiveParty = allowsPosting && functionCode !== "Bank" && (portfolio.includes(functionCode) || party);
  const effectiveBank = hasBankDimension && bankId ? bankId : null;
  const supportsPaymentOptions = functionCode === "Bank" || functionCode === "CardClearing" || functionCode === "CreditCardLiability";
  const paymentOptions = useReferenceOptions("payment-method", supportsPaymentOptions && !locked);
  const methodCodes = functionCode === "Bank" ? ["Transfer", "DebitCard"] :
    functionCode === "CreditCardLiability" ? ["CreditCard"] : ["DebitCard", "CreditCard"];
  const effectiveMethod = supportsPaymentOptions ? paymentMethodId || null :
    functionCode === original?.financialFunction ? original.paymentMethodOptionId : null;
  const propertiesChanged = balanceSide !== (original?.balanceSide ?? "") ||
    functionCode !== (original?.financialFunction ?? "General") || effectiveBank !== (original?.bankAccountId ?? null) ||
    effectiveMethod !== (original?.paymentMethodOptionId ?? null);
  const details: NonNullable<CreateAccount["semantics"]> = {
    balanceSide, financialFunction: functionCode, bankAccountId: effectiveBank,
    paymentMethodOptionId: effectiveMethod,
  };
  const codeLocked = account && (locked || !allowsPosting || !account.isActive ||
    (original && original.financialFunction !== "General"));
  const route = [1, 2, 4, 6].filter(size => size < code.length).map(size => code.slice(0, size));
  const save = useMutation({
    mutationFn: () => account
      ? accountingApi.updateAccount(account.accountId, { name: name.trim(), requiresParty: effectiveParty, rowVersion: account.rowVersion ?? "",
          ...(code !== account.code ? { code } : {}),
          ...(propertiesChanged ? { semantics: details } : {}) })
      : accountingApi.createAccount({ accountId, tenantId, code, name: name.trim(), accountType: type,
          allowsPosting, requiresParty: effectiveParty, semantics: details }),
    onSuccess: value => onSaved(value, !account), onError: error => toast.error(error.message),
  });
  const failed = balances.isError ? balances : functions.isError ? functions : null;
  const loading = balances.isPending || functions.isPending;
  const configurationDisabled = locked || save.isPending || account?.isActive === false;
  const canChooseFunction = allowsPosting && !!type && !!balanceSide &&
    (!locked || canEnablePortfolio) && !save.isPending && account?.isActive !== false;
  const validatesProperties = !account || propertiesChanged;
  const compatible = functionCode === "General" || eligible.includes(functionCode);
  const canSave = !save.isPending && !!code && code.length !== 3 && code.length !== 5 && !!name.trim() && !!type &&
    (!account || !!account.rowVersion) &&
    (!validatesProperties || (!!balanceSide && compatible && (!requiresBank || !!effectiveBank) && !failed && !loading));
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
        <div className="space-y-2"><Label htmlFor="puc-type">Tipo de cuenta</Label><Select value={type} disabled={!!account || save.isPending || typesLoading} onValueChange={nextType => { setType(nextType); setFinancialFunction("General"); setBankId(""); setPaymentMethodId(""); }}><SelectTrigger id="puc-type"><SelectValue placeholder="Seleccionar tipo"/></SelectTrigger><SelectContent>{types.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select>
          {typesError && <div role="alert"><p>{typesError.message}</p><Button type="button" variant="outline" onClick={onRetryTypes}>Reintentar tipos de cuenta</Button></div>}
          {!typesLoading && !typesError && types.length === 0 && <p>No hay tipos de cuenta activos.</p>}
        </div>
        {loading ? <p>Cargando propiedades contables…</p> : failed ? <div role="alert"><p>{failed.error?.message}</p><Button type="button" variant="outline" onClick={() => void failed.refetch()}>Reintentar</Button></div> : <>
          <div className="space-y-2">
            <Label htmlFor="puc-balance">Naturaleza del saldo</Label>
            <Select value={balanceSide} disabled={configurationDisabled} onValueChange={value => { setBalanceSide(value); setFinancialFunction("General"); setBankId(""); setPaymentMethodId(""); }}>
              <SelectTrigger id="puc-balance"><SelectValue placeholder="Débito o crédito"/></SelectTrigger>
              <SelectContent>{balances.data?.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent>
            </Select>
          </div>
          {(!account || allowsPosting) && <div className="space-y-2">
            <Label htmlFor="puc-function">Función financiera</Label>
            <Select value={allowsPosting && type && balanceSide ? functionCode : ""} disabled={!canChooseFunction}
              onValueChange={value => { setFinancialFunction(value); setBankId(""); setPaymentMethodId(""); setPickedBank(null); }}>
              <SelectTrigger id="puc-function"><SelectValue placeholder="Seleccionar función"/></SelectTrigger>
              <SelectContent>{functions.data?.filter(item => item.code === functionCode || item.code === "General" || eligible.includes(item.code))
                .map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent>
            </Select>
            {!account && (!allowsPosting || !type || !balanceSide) &&
              <p className="text-xs text-muted-foreground">Completa el código de auxiliar, el tipo y la naturaleza para elegir la función.</p>}
            {guidance[functionCode] && <p className="text-xs text-muted-foreground">{guidance[functionCode]}</p>}
            {locked && <p className="text-xs text-muted-foreground">{canEnablePortfolio
              ? "Puedes habilitar cartera o anticipos para los próximos comprobantes. Los movimientos anteriores se conservan."
              : "La función y los vínculos de esta cuenta están protegidos por sus movimientos."}</p>}
          </div>}
          {hasBankDimension && !configurationDisabled && <PagedEntitySelect<BankAccountOption>
            queryKey={["bank-account-options", tenantId]}
            ariaLabel="Cuenta bancaria"
            value={bankId}
            onChange={(id, _, item) => { setBankId(id); setPickedBank(item ?? null); }}
            selectedOption={pickedBank ? { value: pickedBank.bankAccountId, label: pickedBank.displayName } :
              bankId ? { value: bankId, label: "Cuenta bancaria vinculada" } : null}
            loadPage={(search, page, pageSize) => accountingApi.bankAccountOptions({ search, page, pageSize })}
            getOption={item => ({ value: item.bankAccountId, label: item.displayName })}
            placeholder="Seleccionar cuenta bancaria"
            searchPlaceholder="Buscar banco o cuenta…"
          />}
          {supportsPaymentOptions && !configurationDisabled && <div className="space-y-2">
            <Label htmlFor="puc-method">Medio de pago del auxiliar</Label>
            <Select value={paymentMethodId || "none"} onValueChange={id => setPaymentMethodId(id === "none" ? "" : id)}>
              <SelectTrigger id="puc-method"><SelectValue/></SelectTrigger>
              <SelectContent>
                <SelectItem value="none">Se indica en la operación</SelectItem>
                {paymentOptions.data?.filter(item => methodCodes.includes(item.code)).map(item =>
                  <SelectItem key={item.id} value={item.id}>{item.label}</SelectItem>)}
              </SelectContent>
            </Select>
          </div>}
        </>}
        <label className="flex items-center gap-2 text-sm">
          <Checkbox checked={effectiveParty} disabled={!allowsPosting || save.isPending || functionCode === "Bank" || portfolio.includes(functionCode)}
            onCheckedChange={checked => setParty(checked === true)}/>
          Exigir tercero en cada partida
        </label>
        {save.isError && <p role="alert" className="text-sm text-destructive">{save.error.message}</p>}
        <DialogFooter><Button type="button" variant="outline" disabled={save.isPending} onClick={onClose}>Cancelar</Button><Button disabled={!canSave}>{save.isPending ? "Guardando…" : account ? "Guardar cambios" : "Crear cuenta"}</Button></DialogFooter>
      </form>
    </DialogContent>
  </Dialog>;
}
