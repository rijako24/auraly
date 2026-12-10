"use client";

import { useEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { flushSync } from "react-dom";
import { Check, LoaderCircle, MapPin, MessageCircle, Minus, Plus, Store, Trash2 } from "lucide-react";
import { Button } from "@/components/ui/button";
import styles from "./public-restaurant-menu.module.css";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { Textarea } from "@/components/ui/textarea";
import { formatCurrency } from "@/lib/utils";
import { buildRestaurantStaffOrderPath } from "@/lib/restaurant-links";
import {
  postPublicRestaurantOrder, publicRestaurantOrderMode,
  type PublicRestaurantOrderMode, type PublicRestaurantOrderReceipt,
  type PublicRestaurantOrderRequest, type PublicRestaurantQuote, type PublicRestaurantOptionSelection,
  type RestaurantDigitalMenuProduct,
} from "@/services/api/restaurant-digital-menu";

export type RestaurantCartLine = {
  id: string;
  product: RestaurantDigitalMenuProduct;
  quantity: number;
  note: string;
  options?: PublicRestaurantOptionSelection[];
};

type OrderConfirmation = Pick<PublicRestaurantOrderReceipt, "orderNumber" | "total" | "currency"> & {
  whatsAppLink: string | null;
};

function buildWhatsAppLink(receipt: PublicRestaurantOrderReceipt, order: PublicRestaurantOrderRequest, origin: string) {
  if (!/^\+[1-9][0-9]{6,14}$/.test(receipt.whatsAppNumber)) return null;
  const staffPath = buildRestaurantStaffOrderPath(receipt.orderNumber, receipt);
  if (!staffPath) return null;
  const staffLink = new URL(staffPath, origin);
  const message = [`Hola, hice el pedido ${staffLink.href}`, "",
    `*Nombre* ${order.name}`, `*Teléfono* ${order.phone}`,
    `*Entrega* ${order.mode === publicRestaurantOrderMode.delivery ? "Domicilio" : "Recoger en el restaurante"}`];
  if (order.address) message.push(`*Dirección* ${order.address}`);
  message.push(`*Total de productos* ${formatCurrency(receipt.total, receipt.currency, 0)}`);
  return `https://wa.me/${receipt.whatsAppNumber.slice(1)}?text=${encodeURIComponent(message.join("\n"))}`;
}

function requestError(status: number, body: { detail?: unknown } | null, fallback: string) {
  if (typeof body?.detail === "string" && body.detail.trim()) return body.detail;
  if (status === 429) return "Hay muchos pedidos en este momento. Espera un minuto y reintenta.";
  if (status === 403 || status === 511) return "No hay acceso a la carta. Vuelve a abrir su enlace e inténtalo de nuevo.";
  return fallback;
}

export function PublicRestaurantOrderCart({ code, open, onOpenChange, lines, onLinesChange, pickup, delivery, onEditOptions }: {
  code: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  lines: RestaurantCartLine[];
  onLinesChange: (lines: RestaurantCartLine[]) => void;
  pickup: boolean;
  delivery: boolean;
  onEditOptions: (line: RestaurantCartLine, trigger: HTMLButtonElement) => void;
}) {
  const [selectedMode, setSelectedMode] = useState<PublicRestaurantOrderMode>(publicRestaurantOrderMode.delivery);
  const mode = pickup && delivery ? selectedMode : pickup ? publicRestaurantOrderMode.pickup : publicRestaurantOrderMode.delivery;
  const items = useMemo(() => lines.map(({ product, quantity, note, options }) => ({
    productId: product.productId, quantity, note: note.trim() || null, options,
  })), [lines]);
  const key = JSON.stringify({ code, mode, items });
  const [quoted, setQuoted] = useState<{ key: string; quote: PublicRestaurantQuote } | null>(null);
  const quote = quoted?.key === key ? quoted.quote : null;
  const hasQuote = Boolean(quote);
  const [quoteError, setQuoteError] = useState<{ key: string; text: string } | null>(null);
  const [retryQuote, setRetryQuote] = useState(0);
  const [receipt, setReceipt] = useState<OrderConfirmation | null>(null);
  const [contact, setContact] = useState({ name: "", phone: "", address: "" });
  const [pendingRequest, setPendingRequest] = useState<PublicRestaurantOrderRequest | null>(null);
  const inFlight = useRef(false);
  const heading = useRef<HTMLHeadingElement>(null);
  const [busy, setBusy] = useState(false);
  const [submitMessage, setSubmitMessage] = useState("");
  const isDelivery = mode === publicRestaurantOrderMode.delivery;
  const hasValidQuantities = lines.length > 0 && lines.every(({ quantity, product }) =>
    quantity > 0 && quantity <= 50 && (product.allowsFractionalSale || Number.isInteger(quantity)));
  const pricingError = quoteError?.key === key ? quoteError.text : null;
  const calculating = hasValidQuantities && !quote && !pricingError;

  useEffect(() => {
    if (!open || !hasValidQuantities || hasQuote || pendingRequest) return;
    const controller = new AbortController();
    const debounce = window.setTimeout(async () => {
      try {
        const response = await postPublicRestaurantOrder(code, mode, items, undefined, controller.signal);
        const body = await response.json().catch(() => null);
        if (controller.signal.aborted) return;
        if (response.ok && body?.version && Array.isArray(body.lines)) {
          setQuoted({ key, quote: body });
          setQuoteError(null);
        } else {
          setQuoteError({ key, text: requestError(response.status, body, "No pudimos actualizar el total. Inténtalo de nuevo.") });
        }
      } catch {
        if (!controller.signal.aborted) setQuoteError({ key, text: "Se perdió la conexión al calcular el total." });
      }
    }, 250);
    return () => { window.clearTimeout(debounce); controller.abort(); };
  }, [code, hasQuote, hasValidQuantities, items, key, mode, open, pendingRequest, retryQuote]);

  function changeLine(id: string, edits: Partial<Pick<RestaurantCartLine, "quantity" | "note">>) {
    setSubmitMessage("");
    onLinesChange(lines.map(line => line.id === id ? { ...line, ...edits } : line));
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current || (!pendingRequest && !quote)) return;
    const order = pendingRequest ?? {
      mode, lines: items, idempotencyKey: crypto.randomUUID(), quoteVersion: quote!.version,
      name: contact.name.trim(), phone: contact.phone.trim(), address: isDelivery ? contact.address.trim() : null,
    };
    inFlight.current = true;
    setBusy(true);
    setSubmitMessage("");
    setPendingRequest(order);
    let confirmation: OrderConfirmation | null = null;
    try {
      const response = await postPublicRestaurantOrder(code, order.mode, order.lines, order);
      const body = await response.json().catch(() => null);
      if (response.ok && body?.orderId) {
        confirmation = { orderNumber: body.orderNumber, total: body.total, currency: body.currency,
          whatsAppLink: buildWhatsAppLink(body, order, window.location.origin) };
        setPendingRequest(null);
        setContact({ name: "", phone: "", address: "" });
        setSelectedMode(publicRestaurantOrderMode.delivery);
        setQuoted(null);
        onLinesChange([]);
      } else if (response.status === 409 && body?.version && Array.isArray(body.lines)) {
        setQuoted({ key, quote: body });
        setPendingRequest(null);
        setSubmitMessage("El total cambió. Confirma el nuevo importe para registrar el pedido.");
      } else if (response.status >= 400 && response.status < 500 && response.status !== 429) {
        setPendingRequest(null);
        setSubmitMessage(requestError(response.status, body, "Revisa los datos de contacto del pedido e inténtalo de nuevo."));
      } else {
        setSubmitMessage(requestError(response.status, body, "No pudimos confirmar el envío. Reintenta con este mismo pedido."));
      }
    } catch {
      setSubmitMessage("Se perdió la conexión. Reintenta para confirmar el envío de este pedido.");
    } finally {
      setBusy(false);
      inFlight.current = false;
    }
    if (confirmation) {
      flushSync(() => setReceipt(confirmation));
      if (confirmation.whatsAppLink && navigator.userActivation?.isActive !== false)
        window.open(confirmation.whatsAppLink, "_blank", "noopener,noreferrer");
    }
  }

  function changeOpen(next: boolean) {
    if (busy || pendingRequest) return;
    if (!next) setReceipt(null);
    onOpenChange(next);
  }

  const mainQuoteLines = useMemo(() => {
    const entries = new Map<number, { product: PublicRestaurantQuote["lines"][number]; extras: PublicRestaurantQuote["lines"] }>();
    quote?.lines.forEach((line, index) => {
      if (line.parentLine == null) entries.set(index + 1, { product: line, extras: [] });
      else entries.get(line.parentLine)?.extras.push(line);
    });
    return Array.from(entries.values());
  }, [quote]);
  const locked = busy || Boolean(pendingRequest);

  return <Dialog open={open} onOpenChange={changeOpen}>
    <DialogContent className={`${styles.theme} ${styles.sheet} flex flex-col gap-0 overflow-hidden border-border bg-card p-0`} overlayClassName="bg-slate-950/60" onOpenAutoFocus={event => {
      event.preventDefault();
      heading.current?.focus();
    }}>
      <DialogHeader className="shrink-0 border-b px-4 py-4 pr-12 text-left sm:px-6">
        <DialogTitle ref={heading} tabIndex={-1} className={`${styles.sectionTitle} focus:outline-none`}>{receipt ? "Pedido registrado" : "Tu pedido"}</DialogTitle>
        <DialogDescription className="sr-only">{receipt ? "Comparte los datos del pedido con el restaurante." : "Ajusta los productos y completa los datos de entrega."}</DialogDescription>
      </DialogHeader>
      {receipt ? <div className="space-y-3 overflow-y-auto p-4 sm:p-6">
        <div className="rounded-xl bg-accent px-4 py-3 text-foreground">
          <p className="flex items-center gap-2 font-semibold"><Check className="h-5 w-5 text-primary" />{receipt.orderNumber}</p>
          <p className="mt-1.5 text-sm">Total de productos {formatCurrency(receipt.total, receipt.currency, 0)}</p>
        </div>
        {receipt.whatsAppLink && <Button asChild className="min-h-12 w-full">
          <a href={receipt.whatsAppLink} target="_blank" rel="noopener noreferrer"><MessageCircle className="mr-2 h-5 w-5" />Abrir WhatsApp de la sede</a>
        </Button>}
        <Button variant="outline" className="min-h-11 w-full" onClick={() => changeOpen(false)}>Volver a la carta</Button>
      </div> : <form onSubmit={submit} className="flex min-h-0 flex-col">
        <div className="min-h-0 overflow-y-auto overscroll-contain px-4 py-4 sm:px-6">
          <fieldset disabled={locked} className="min-w-0 space-y-4">
            {pickup && delivery ? <Tabs value={String(mode)} onValueChange={value => {
              setSubmitMessage("");
              setSelectedMode(value === String(publicRestaurantOrderMode.delivery) ? publicRestaurantOrderMode.delivery : publicRestaurantOrderMode.pickup);
            }}>
              <TabsList aria-label="Cómo recibir el pedido" className="relative grid h-12 w-full grid-cols-2 rounded-xl border border-border bg-muted p-1">
                <span aria-hidden className={`pointer-events-none absolute inset-y-1 left-1 w-[calc(50%-0.25rem)] rounded-lg border border-border bg-background shadow-sm transition-transform duration-200 motion-reduce:transition-none ${isDelivery ? "translate-x-full" : "translate-x-0"}`} />
                <TabsTrigger value={String(publicRestaurantOrderMode.pickup)} className="relative z-10 h-full gap-2 data-[state=active]:bg-transparent data-[state=active]:text-primary data-[state=active]:shadow-none"><Store size={16} aria-hidden />Recoger</TabsTrigger>
                <TabsTrigger value={String(publicRestaurantOrderMode.delivery)} className="relative z-10 h-full gap-2 data-[state=active]:bg-transparent data-[state=active]:text-primary data-[state=active]:shadow-none"><MapPin size={16} aria-hidden />Domicilio</TabsTrigger>
              </TabsList>
            </Tabs> : <p className="flex items-center gap-2 text-sm font-medium">{isDelivery ? <MapPin size={16} aria-hidden /> : <Store size={16} aria-hidden />}{isDelivery ? "Domicilio" : "Recogida en el local"}</p>}
            {!lines.length ? <p className="py-5 text-sm text-muted-foreground">Agrega un producto de la carta.</p> : <>
              <ul className="divide-y border-y" aria-label="Productos en el pedido">
                {lines.map((line, index) => {
                  const pricedLine = mainQuoteLines[index];
                  const extras = pricedLine ? pricedLine.extras.map(extra => ({
                    name: extra.name, quantity: extra.quantity, total: extra.lineTotal,
                  })) : (line.options ?? []).map(option => ({
                    name: line.product.optionGroups?.find(group => group.groupId === option.groupId)
                      ?.options.find(choice => choice.productId === option.productId)?.name,
                    quantity: line.quantity * (option.quantity ?? 1), total: null,
                  }));
                  return <li key={line.id} className="space-y-2.5 py-4">
                  <div className="flex flex-wrap items-start justify-between gap-2">
                    <div className="min-w-0 flex-1"><p className="break-words text-sm font-semibold leading-snug">{line.product.name}</p>
                      {quote && pricedLine && <p className="mt-1 text-sm tabular-nums text-muted-foreground">{formatCurrency(pricedLine.product.lineTotal, quote.currency, 2)}</p>}
                    </div>
                    <div className="flex shrink-0 items-center gap-1.5">
                      <div className="flex items-center rounded-lg border">
                        <Button type="button" variant="ghost" size="icon" className="size-9 rounded-r-none" aria-label={`Disminuir ${line.product.name}`} disabled={line.quantity <= 1}
                          onClick={() => changeLine(line.id, { quantity: Number((line.quantity - 1).toFixed(3)) })}><Minus size={15} /></Button>
                        <Input type="number" min={line.product.allowsFractionalSale ? 0.001 : 1} max={50} step={line.product.allowsFractionalSale ? 0.001 : 1} required
                          className="h-9 w-12 rounded-none border-y-0 px-0.5 text-center text-base tabular-nums shadow-none [appearance:textfield] [&::-webkit-inner-spin-button]:appearance-none [&::-webkit-outer-spin-button]:appearance-none"
                          aria-label={`Cantidad de ${line.product.name}`} value={line.quantity || ""}
                          onChange={event => changeLine(line.id, { quantity: Number(event.target.value) })} />
                        <Button type="button" variant="ghost" size="icon" className="size-9 rounded-l-none" aria-label={`Aumentar ${line.product.name}`} disabled={line.quantity + 1 > 50}
                          onClick={() => changeLine(line.id, { quantity: Number((line.quantity + 1).toFixed(3)) })}><Plus size={15} /></Button>
                      </div>
                      <Button type="button" variant="ghost" size="icon" className="size-9 text-muted-foreground hover:bg-destructive/10 hover:text-destructive" aria-label={`Eliminar ${line.product.name}`}
                        onClick={() => { setSubmitMessage(""); onLinesChange(lines.filter(item => item.id !== line.id)); }}><Trash2 size={16} /></Button>
                    </div>
                  </div>
                  {!!extras.length && <ul aria-label={`Adicionales de ${line.product.name}`} className="space-y-1 rounded-lg bg-muted/40 px-2.5 py-2 text-sm">
                    {extras.map((extra, position) => <li key={`${extra.name}-${position}`} className="flex items-baseline justify-between gap-3">
                      <span className="min-w-0 break-words text-muted-foreground">
                        {extra.quantity.toLocaleString("es-CO", { maximumFractionDigits: 3 })} × {extra.name}
                      </span>
                      {quote && extra.total !== null && <span className="shrink-0 font-medium tabular-nums">{formatCurrency(extra.total, quote.currency, 2)}</span>}
                    </li>)}
                  </ul>}
                  {!!line.product.optionGroups?.length && <Button type="button" variant="outline" size="sm" aria-haspopup="dialog"
                    aria-label={`Editar adicionales de ${line.product.name}`} className="min-h-10 gap-1.5 text-primary hover:text-primary"
                    onClick={event => { setSubmitMessage(""); onEditOptions(line, event.currentTarget); }}>
                    <Plus size={15} aria-hidden />{line.options?.length ? "Editar adicionales" : "Agregar adicionales"}
                  </Button>}
                  <Textarea aria-label={`Indicaciones para ${line.product.name}`} placeholder="Indicaciones opcionales" rows={2} maxLength={250}
                    className="min-h-14 resize-y rounded-lg bg-muted/35 text-base leading-snug shadow-none"
                    value={line.note} onChange={event => changeLine(line.id, { note: event.target.value })} />
                  {line.quantity > 1 && lines.length < 40 && <Button variant="link" className="h-auto px-0 text-xs" type="button" onClick={() => {
                    setSubmitMessage("");
                    onLinesChange(lines.flatMap(item => item.id === line.id
                      ? [{ ...item, quantity: Number((item.quantity - 1).toFixed(3)) }, { ...item, id: crypto.randomUUID(), quantity: 1, note: "" }]
                      : [item]));
                  }}>Separar una porción</Button>}
                </li>;
                })}
              </ul>
              <div className="grid gap-3 sm:grid-cols-2">
                <label className="text-sm font-medium">Nombre<Input className="mt-1 min-h-11 text-base" autoComplete="name" required maxLength={150}
                  value={contact.name} onChange={event => setContact({ ...contact, name: event.target.value })} /></label>
                <label className="text-sm font-medium">Teléfono<Input className="mt-1 min-h-11 text-base" type="tel" autoComplete="tel" required maxLength={30}
                  value={contact.phone} onChange={event => setContact({ ...contact, phone: event.target.value })} /></label>
                {isDelivery && <label className="text-sm font-medium sm:col-span-2">Dirección de entrega<Input className="mt-1 min-h-11 text-base"
                  autoComplete="street-address" required maxLength={500} value={contact.address} onChange={event => setContact({ ...contact, address: event.target.value })} /></label>}
              </div>
            </>}
          </fieldset>
          {(pricingError || submitMessage) && <div role="alert" className="mt-4 rounded-lg border border-amber-200 bg-amber-50 p-3 text-sm text-amber-950">
            {submitMessage || pricingError}
            {pricingError && !locked && <Button type="button" variant="link" className="ml-1 h-auto px-1 py-0" onClick={() => {
              setQuoteError(null); setRetryQuote(value => value + 1);
            }}>Actualizar total</Button>}
          </div>}
        </div>
        <div className="shrink-0 space-y-2.5 border-t bg-card px-4 pt-3 pb-[max(0.75rem,env(safe-area-inset-bottom))] sm:px-6">
          <p role="status" className="flex items-center justify-between gap-2 text-sm font-semibold"><span>Total de productos</span>
            {quote ? <strong className="text-lg tabular-nums text-primary">{formatCurrency(quote.total, quote.currency, 0)}</strong>
              : <span className="flex items-center gap-2 text-muted-foreground">{calculating && <LoaderCircle size={15} className="text-primary motion-safe:animate-spin" aria-hidden />}{calculating ? "Calculando…" : "—"}</span>}
          </p>
          {isDelivery && <p className="text-xs text-muted-foreground">El restaurante confirma el costo de entrega.</p>}
          <Button type="submit" disabled={busy || (!quote && !pendingRequest)} className="min-h-12 w-full rounded-full">
            {busy ? "Registrando pedido…" : pendingRequest ? "Confirmar y abrir WhatsApp" : "Registrar y abrir WhatsApp"}
          </Button>
        </div>
      </form>}
    </DialogContent>
  </Dialog>;
}
