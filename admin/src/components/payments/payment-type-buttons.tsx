import { cn } from "@/lib/utils";

export function PaymentTypeButtons({ methods, onSelect, className, compact = false }: {
  methods: ReadonlyArray<{ code: string; label: string; shortLabel?: string; shortcut?: string; disabled?: boolean }>;
  onSelect: (code: string) => void;
  className?: string;
  compact?: boolean;
}) {
  return <div role="group" aria-label="Tipos de pago" className={cn("grid grid-cols-2 gap-2", className)}>
    {methods.map(({ code, label, shortLabel, shortcut, disabled }) => <button
      key={code}
      type="button"
      aria-label={shortLabel ? label : undefined}
      disabled={disabled}
      onClick={() => onSelect(code)}
      className={cn("flex items-center justify-between rounded-lg border border-slate-300 px-3 py-2 text-left text-sm font-semibold outline-none transition hover:border-teal-500 hover:bg-teal-50 focus:ring-2 focus:ring-teal-600/20 disabled:opacity-45", compact ? "min-h-10 gap-2 dark:border-slate-700 dark:hover:bg-teal-950" : "min-h-12 gap-3")}
    >
      <span className={cn("min-w-0 leading-tight", shortLabel ? "whitespace-nowrap" : "whitespace-normal")}>{shortLabel ?? label}</span>
      {shortcut && <span className="shrink-0 rounded bg-slate-100 px-1.5 py-0.5 text-xs text-slate-600">{shortcut}</span>}
    </button>)}
  </div>;
}
