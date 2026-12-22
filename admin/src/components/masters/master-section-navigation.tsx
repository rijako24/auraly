import type { LucideIcon } from "lucide-react";

type MasterSection<T extends string> = {
  id: T;
  label: string;
  detail?: string;
  icon: LucideIcon;
};

export function MasterSectionNavigation<T extends string>({ label, sections, value, onChange, columns = "sm:grid-cols-2 xl:grid-cols-5", compact = false }: {
  label: string;
  sections: readonly MasterSection<T>[];
  value: T;
  onChange: (value: T) => void;
  columns?: string;
  compact?: boolean;
}) {
  return <nav aria-label={label} className={`grid ${compact ? "gap-2 sm:gap-3" : "gap-3"} ${columns}`}>
    {sections.map(({ id, label, detail, icon: Icon }) => <button key={id} type="button" aria-label={label}
      aria-pressed={value === id} onClick={() => onChange(id)}
      className={`flex min-w-0 items-center rounded-2xl border text-left transition-colors focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary ${compact ? "gap-2 p-3 sm:gap-3 sm:p-4" : "gap-3 p-4"} ${value === id ? "border-primary bg-primary/5 shadow-sm" : "bg-card hover:bg-muted/40"}`}>
      <span className="shrink-0 rounded-xl bg-primary/10 p-2 text-primary"><Icon aria-hidden className={compact ? "size-4 sm:size-5" : "size-5"} /></span>
      <span className="min-w-0"><b className={`block break-words ${compact ? "text-sm sm:text-base" : ""}`}>{label}</b>
        {detail && <small className={`text-muted-foreground ${compact ? "mt-0.5 hidden leading-snug md:block" : ""}`}>{detail}</small>}
      </span>
    </button>)}
  </nav>;
}
