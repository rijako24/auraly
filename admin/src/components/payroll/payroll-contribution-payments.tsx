"use client";

import { useId, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Plus, RefreshCw } from "lucide-react";
import { toast } from "sonner";
import { PaymentMethodSelect } from "@/components/payments/payment-method-select";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { DatePicker } from "@/components/ui/date-picker";
import { Dialog, DialogClose, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, DialogTrigger } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { useBusinessDates } from "@/hooks/use-business-dates";
import { accountingStatusLabel } from "@/lib/accounting-labels";
import type { PaymentMethod } from "@/services/api/payment-methods";
import { payrollApi, type PayPayrollContributionsRequest } from "@/services/api/payroll";

const cop = new Intl.NumberFormat("es-CO", { style: "currency", currency: "COP", maximumFractionDigits: 4 });
export const payrollContributionPaymentsQueryKey = "payroll-contribution-payments";

export function PayrollContributionPayments({ tenantId, businessId, canPay }: {
  tenantId: string; businessId: string; canPay: boolean;
}) {
  const dates = useBusinessDates(businessId);
  const today = dates.today();
  const paymentDateId = useId();
  const [month, setMonth] = useState(today.slice(0, 7));
  const [page, setPage] = useState(1);
  const [formOpen, setFormOpen] = useState(false);
  const [selection, setSelection] = useState<Set<string>>(() => new Set());
  const [reference, setReference] = useState("");
  const [paymentDate, setPaymentDate] = useState(today);
  const [form, setForm] = useState<PaymentMethod>();
  const [commandId, setCommandId] = useState(() => crypto.randomUUID());
  const client = useQueryClient();
  const period = month + "-01";
  const scope = [payrollContributionPaymentsQueryKey, tenantId, businessId, period];
  const query = useQuery({
    queryKey: [...scope, page],
    queryFn: () => payrollApi.contributionPayments(period, page),
    enabled: /^\d{4}-\d{2}$/.test(month),
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    retry: false,
  });
  const save = useMutation({
    mutationFn: (request: PayPayrollContributionsRequest) => payrollApi.payContributions(request),
    onSuccess: ({ workspace }) => {
      void client.invalidateQueries({ queryKey: scope, refetchType: "none" });
      client.setQueryData([...scope, 1], workspace);
      setPage(1);
      setFormOpen(false);
      toast.success("Egreso de aportes registrado");
    },
  });
  const busy = save.isPending;
  const balances = query.data?.balances ?? [];
  const hasPayableBalances = balances.some(row => row.canPay);
  const showPaymentDetails = hasPayableBalances || reference !== "" || Boolean(form) || paymentDate !== today;
  const chosen = balances.filter(row => row.canPay && selection.has(row.partyId));
  const total = chosen.reduce((sum, row) => sum + Math.round(row.available * 10000), 0) / 10000;
  const history = query.data?.payments;

  async function refreshBalances() {
    const result = await query.refetch();
    if (!result.isSuccess) return;
    const available = new Set(result.data.balances.filter(row => row.canPay).map(row => row.partyId));
    setSelection(current => new Set([...current].filter(id => available.has(id))));
    save.reset();
  }

  return <Dialog open={formOpen} onOpenChange={open => {
    if (busy) return;
    if (open) {
      setSelection(new Set());
      setReference("");
      setPaymentDate(today);
      setForm(undefined);
      setCommandId(crypto.randomUUID());
      save.reset();
    }
    setFormOpen(open);
  }}>
    <Card>
      <CardHeader>
        <div className="flex flex-wrap items-center justify-between gap-2">
          <CardTitle>Egresos del período</CardTitle>
          {canPay && <DialogTrigger asChild>
            <Button type="button" disabled={!query.data || query.isFetching}>
              <Plus className="size-4"/>Nuevo egreso
            </Button>
          </DialogTrigger>}
        </div>
        <div className="flex flex-wrap items-end gap-3">
          <label className="grid min-w-40 gap-1.5 text-sm font-medium">Período de aportes
            <Input type="month" min="2000-01" max={today.slice(0, 7)} value={month} disabled={busy}
              onChange={event => {
                setMonth(event.target.value);
                setPage(1);
              }}/>
          </label>
          <Button type="button" variant="outline" disabled={busy || query.isFetching || !month}
            onClick={() => void query.refetch()}><RefreshCw className="size-4"/>Actualizar</Button>
        </div>
      </CardHeader>
      <CardContent className="space-y-3">
        {query.isPending && month && <p role="status" className="text-sm text-muted-foreground">Consultando egresos…</p>}
        {query.isError && <p role="alert" className="text-sm text-destructive">{query.error.message}</p>}
        {history && (history.totalCount === 0 ? (
          <p className="rounded-lg border px-4 py-3 text-sm text-muted-foreground">
            Este período todavía no tiene egresos de aportes registrados.
          </p>
        ) : <ul className="divide-y rounded-lg border">
          {history.items.map(row => <li key={row.paymentBatchId} className="flex flex-wrap justify-between gap-x-4 gap-y-2 px-4 py-3 text-sm">
            <div className="min-w-0 break-words"><strong>{row.reference}</strong>
              <p className="text-xs text-muted-foreground">{dates.formatDate(row.paymentDate)} · {row.paymentMethodName}</p></div>
            <div className="flex flex-wrap items-center gap-3">
              <strong className="tabular-nums">{cop.format(row.total)}</strong>
              <Badge variant={row.isPaid ? "secondary" : "outline"}>
                {row.isPaid ? "Contabilizado" : accountingStatusLabel(row.accountingStatus)}
              </Badge>
            </div>
          </li>)}
        </ul>)}
        {history && history.totalPages > 1 && <div className="flex items-center justify-end gap-2 text-sm">
          <Button type="button" variant="outline" size="sm" onClick={() => setPage(page - 1)} disabled={page <= 1 || busy}>Anterior</Button>
          <span>Página {page} de {history.totalPages}</span>
          <Button type="button" variant="outline" size="sm" onClick={() => setPage(page + 1)}
            disabled={page >= history.totalPages || busy}>Siguiente</Button>
        </div>}
      </CardContent>
    </Card>
    <DialogContent showClose={!busy} className="flex max-h-[92dvh] w-[calc(100%_-_1rem)] flex-col overflow-hidden rounded-lg p-0 sm:max-w-4xl">
      <DialogHeader className="px-4 pt-5 text-left sm:px-6">
        <DialogTitle>Nuevo egreso de aportes</DialogTitle>
        <DialogDescription>Selecciona las entidades incluidas en la planilla que vas a registrar.</DialogDescription>
      </DialogHeader>
      <form className="flex min-h-0 flex-col"
        onSubmit={event => {
          event.preventDefault();
          if (!form || !reference.trim() || total <= 0 || busy || query.isFetching || paymentDate < period) return;
          save.mutate({ paymentBatchId: commandId, period, paymentDate, paymentMethodId: form.paymentMethodId,
            reference: reference.trim(), partyIds: chosen.map(row => row.partyId), expectedTotal: total });
        }}>
        <div className="min-h-0 space-y-4 overflow-y-auto px-4 py-2 sm:px-6">
          {balances.length === 0 ? (
            <p className="rounded-lg border p-4 text-sm text-muted-foreground">Este período no tiene aportes contabilizados a entidades.</p>
          ) : <div className="divide-y rounded-lg border">
            <div className="hidden grid-cols-[minmax(11rem,2fr)_repeat(4,minmax(0,1fr))] gap-3 bg-muted/40 px-4 py-2 text-xs font-semibold text-muted-foreground md:grid">
              <span>Entidad</span><span className="text-right">Causado</span><span className="text-right">En proceso</span>
              <span className="text-right">Pagado</span><span className="text-right">Disponible</span>
            </div>
            {balances.map(row => <div key={row.partyId}
              className="grid gap-2 px-4 py-3 text-sm md:grid-cols-[minmax(11rem,2fr)_repeat(4,minmax(0,1fr))] md:items-center md:gap-3">
              <label className="flex min-w-0 items-center gap-2">
                {hasPayableBalances && <Checkbox checked={row.canPay && selection.has(row.partyId)} disabled={!row.canPay || busy}
                  onCheckedChange={value => setSelection(current => {
                    const next = new Set(current);
                    if (value) next.add(row.partyId); else next.delete(row.partyId);
                    return next;
                  })}/>}
                <span className="min-w-0 break-words"><strong className="block">{row.name}</strong>
                  {row.nit && <span className="block text-xs text-muted-foreground">NIT {row.nit}</span>}</span>
              </label>
              <span className="flex justify-between gap-2 tabular-nums md:block md:text-right"><span className="md:hidden">Causado</span>{cop.format(row.accrued)}</span>
              <span className="flex justify-between gap-2 tabular-nums md:block md:text-right"><span className="md:hidden">En proceso</span>{cop.format(row.inProcess)}</span>
              <span className="flex justify-between gap-2 tabular-nums md:block md:text-right"><span className="md:hidden">Pagado</span>{cop.format(row.paid)}</span>
              <span className="flex justify-between gap-2 font-semibold tabular-nums md:block md:text-right">
                <span className="md:hidden">Disponible</span>{cop.format(row.available)}
                {!!row.available && !row.canPay && <span className="block text-xs font-normal text-muted-foreground">Revisar saldo o cuenta original</span>}
              </span>
            </div>)}
          </div>}
          {balances.length > 0 && !hasPayableBalances &&
            <p className="text-sm text-muted-foreground">Este período no tiene aportes disponibles para pagar.</p>}
          {showPaymentDetails && <div className="grid gap-4 rounded-xl border bg-muted/20 p-4 md:grid-cols-3">
            <label className="grid gap-1.5 text-sm font-medium">Referencia de la planilla
              <Input value={reference} onChange={event => setReference(event.target.value)} maxLength={100} required disabled={busy}/>
            </label>
            <div className="grid gap-1.5 text-sm font-medium">
              <label htmlFor={paymentDateId}>Fecha del egreso</label>
              <DatePicker id={paymentDateId} value={paymentDate} onChange={setPaymentDate} today={today} min={period} disabled={busy}/>
            </div>
            <div className="grid min-w-0 gap-1.5 text-sm font-medium"><span>Forma de pago</span>
              <PaymentMethodSelect tenantId={tenantId} businessId={businessId} usage="Payroll" value={form?.paymentMethodId ?? ""}
                name={form?.name} ariaLabel="Forma de pago de aportes" disabled={busy} onChange={setForm} wrapLabels/>
            </div>
          </div>}
          {(save.isError || query.isError) && <div className="flex flex-wrap items-center justify-between gap-3 rounded-lg border p-3">
            <p role="alert" className="text-sm text-destructive">{query.error?.message ?? save.error?.message}</p>
            <Button type="button" variant="outline" size="sm" disabled={busy || query.isFetching}
              onClick={() => void refreshBalances()}>
              <RefreshCw className="size-4"/>{query.isFetching ? "Actualizando saldos…" : "Actualizar saldos"}
            </Button>
          </div>}
        </div>
        <div className="flex flex-wrap items-center justify-between gap-3 border-t px-4 py-3 sm:px-6">
          {showPaymentDetails && <div className="grid text-sm">
            <span className="text-muted-foreground">Total seleccionado</span>
            <strong className="text-base tabular-nums">{cop.format(total)}</strong>
          </div>}
          <DialogFooter className="ml-auto flex-row flex-wrap justify-end [&>*]:w-auto">
            <DialogClose asChild>
              <Button type="button" variant="outline" disabled={busy}>{showPaymentDetails ? "Cancelar" : "Cerrar"}</Button>
            </DialogClose>
            {showPaymentDetails && <Button type="submit"
              disabled={!form || !reference.trim() || !paymentDate || paymentDate < period || total <= 0 || busy || query.isFetching}>
              {busy ? "Registrando egreso…" : "Registrar egreso"}
            </Button>}
          </DialogFooter>
        </div>
      </form>
    </DialogContent>
  </Dialog>;
}
