"use client";

import { CheckCircle2, KeyRound, RefreshCw, ShieldCheck, Smartphone } from "lucide-react";
import { FormEvent, useEffect, useRef, useState } from "react";
import type { PosApprovalRequest } from "@/services/pos/pos-approval-client";
import { createApprovalRefresh } from "@/services/pos/pos-approval-synchronization";
import { usePosModalBehavior } from "./use-pos-modal-behavior";

export function PosSupervisorApprovalDialog({
  approval,
  allowRemote,
  busy,
  error,
  loadApproval,
  subscribeApprovals,
  onRemoteApproved,
  onLocalSecret,
  onRetry,
  onCancel,
}: {
  approval: PosApprovalRequest | null;
  allowRemote: boolean;
  busy: boolean;
  error: string | null;
  loadApproval: (approvalRequestId: string) => Promise<PosApprovalRequest>;
  subscribeApprovals: (onChanged: () => void) => Promise<() => void>;
  onRemoteApproved: (approvalId: string) => Promise<void>;
  onLocalSecret: (secret: string) => Promise<void>;
  onRetry: () => Promise<void>;
  onCancel: () => void;
}) {
  const [secret, setSecret] = useState("");
  const [channelError, setChannelError] = useState<string | null>(null);
  const [expired, setExpired] = useState(false);
  const modal = useRef<HTMLElement>(null);
  const secretInput = useRef<HTMLInputElement>(null);
  usePosModalBehavior({
    modalRef: modal,
    initialFocusRef: secretInput,
    escapeDisabled: busy,
    onEscape: onCancel,
  });
  const onRemoteApprovedRef = useRef(onRemoteApproved);
  useEffect(() => { onRemoteApprovedRef.current = onRemoteApproved; }, [onRemoteApproved]);

  useEffect(() => {
    if (!approval || !allowRemote) return;
    setChannelError(null);
    setExpired(false);
    let active = true;
    let resolved = false;
    let dispose: (() => void) | undefined;
    const refresh = createApprovalRefresh(async () => {
      if (!active || resolved) return;
      try {
        const current = await loadApproval(approval.approvalRequestId);
        if (!active || resolved) return;
        setChannelError(null);
        if (current.status === "Approved") {
          resolved = true;
          await onRemoteApprovedRef.current(current.approvalRequestId);
        } else if (current.status === "Rejected" || current.status === "Expired") {
          resolved = true;
          setExpired(current.status === "Expired");
          setChannelError(current.status === "Rejected"
            ? "El usuario autorizador rechazó la acción."
            : "La solicitud venció; inténtala nuevamente.");
        }
      } catch (caught) {
        if (active) setChannelError(caught instanceof Error
          ? caught.message
          : "No fue posible confirmar la respuesta del usuario autorizador.");
      }
    });
    void subscribeApprovals(() => void refresh.notify())
      .then((stop) => {
        if (!active) { stop(); return; }
        dispose = stop;
        return refresh.notify();
      })
      .catch((caught) => {
        if (!active) return;
        setChannelError(caught instanceof Error ? caught.message : "Falló el canal de aprobación.");
      });
    return () => { active = false; refresh.dispose(); dispose?.(); };
  }, [allowRemote, approval, loadApproval, subscribeApprovals]);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (secret.trim()) await onLocalSecret(secret);
  }

  return (
    <div className="fixed inset-0 z-[70] grid place-items-center bg-slate-950/70 p-4" data-pos-focus-surface="modal">
      <section ref={modal} tabIndex={-1} role="dialog" aria-modal="true" className="w-full max-w-lg overflow-hidden rounded-3xl bg-white shadow-2xl">
        <header className="bg-gradient-to-r from-slate-950 to-teal-950 p-6 text-white">
          <div className="flex items-center gap-3">
            <span className="grid h-12 w-12 place-items-center rounded-2xl bg-teal-400/15 text-teal-200">
              <ShieldCheck className="h-6 w-6" />
            </span>
            <div>
              <p className="text-xs font-bold uppercase tracking-[0.2em] text-teal-200">Acción protegida</p>
              <h2 className="mt-1 text-xl font-black">Autorización requerida</h2>
            </div>
          </div>
        </header>
        <div className="p-6">
          {allowRemote && (
            <div className="rounded-2xl border border-teal-200 bg-teal-50 p-5 text-center">
              <Smartphone className="mx-auto h-8 w-8 text-teal-700" />
              <h3 className="mt-3 font-bold text-slate-950">Esperando respuesta remota</h3>
              <p className="mt-1 text-sm text-slate-600">Un usuario habilitado para aprobar y con el permiso requerido puede responder desde su teléfono o autorizar aquí con su clave.</p>
            </div>
          )}
          <form onSubmit={submit} className={allowRemote ? "mt-4" : undefined}>
              <div className="flex items-start gap-3 rounded-2xl bg-amber-50 p-4 text-amber-950">
                <KeyRound className="mt-0.5 h-5 w-5 shrink-0" />
                <p className="text-sm">Cualquier usuario habilitado para aprobar y que tenga el permiso solicitado puede escribir aquí su credencial de autorización. No se guarda ni se reutiliza.</p>
              </div>
              <label className="mt-5 block text-sm font-bold text-slate-800">
                Credencial del usuario autorizador
                <input ref={secretInput} autoFocus type="password" autoComplete="off" value={secret}
                  onChange={(event) => setSecret(event.target.value)}
                  className="mt-2 h-12 w-full rounded-xl border border-slate-300 px-4 text-lg tracking-widest outline-none focus:border-teal-600 focus:ring-4 focus:ring-teal-600/15" />
              </label>
              <button type="submit" disabled={busy || !secret.trim()}
                className="mt-4 flex h-12 w-full items-center justify-center gap-2 rounded-xl bg-teal-700 font-bold text-white disabled:opacity-50">
                <CheckCircle2 className="h-4 w-4" />
                {busy ? "Validando clave…" : "Autorizar una vez"}
              </button>
            </form>
          {(channelError || error) && <p className="mt-4 rounded-xl bg-red-50 p-3 text-sm font-medium text-red-700">{error || channelError}</p>}
          {(expired || (error && !approval)) && (
            <button
              type="button"
              onClick={() => void onRetry()}
              disabled={busy}
              className="mt-3 flex h-12 w-full items-center justify-center gap-2 rounded-xl bg-teal-700 font-bold text-white transition hover:bg-teal-800 disabled:opacity-50"
            >
              <RefreshCw className="h-4 w-4" />
              {busy ? "Reenviando…" : "Reintentar solicitud remota"}
            </button>
          )}
          <div className="mt-5 flex items-center justify-between gap-3">
            <span />
            <button type="button" onClick={onCancel} disabled={busy} className="h-10 rounded-xl border border-slate-300 px-4 font-semibold text-slate-700">
              Cancelar
            </button>
          </div>
        </div>
      </section>
    </div>
  );
}
