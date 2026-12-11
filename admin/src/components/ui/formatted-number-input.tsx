"use client";

import { forwardRef, useEffect, useState, type KeyboardEventHandler } from "react";
import { Input } from "@/components/ui/input";
import {
  decimalInputFromNumber,
  formatDecimalInput,
  parseDecimalInput,
} from "@/lib/formatted-decimal-input";
import { cn } from "@/lib/utils";

export const FormattedNumberInput = forwardRef<HTMLInputElement, {
  value: string | number;
  onValueChange: (value: number | null) => void;
  onCommit?: (value: number | null) => void;
  kind?: "currency" | "percent" | "number";
  commitMode?: "change" | "blur";
  className?: string;
  disabled?: boolean;
  readOnly?: boolean;
  id?: string;
  onKeyDown?: KeyboardEventHandler<HTMLInputElement>;
  invalid?: boolean;
  ariaLabel?: string;
  placeholder?: string;
  allowNegative?: boolean;
  maximumFractionDigits?: number;
}>(function FormattedNumberInput({
  value,
  onValueChange,
  onCommit,
  kind = "number",
  commitMode = "change",
  className,
  disabled,
  readOnly,
  id,
  onKeyDown,
  invalid = false,
  ariaLabel,
  placeholder,
  allowNegative = false,
  maximumFractionDigits = 4,
}, ref) {
  const canonical = decimalInputFromNumber(value);
  const parsed = parseDecimalInput(canonical, allowNegative, maximumFractionDigits);
  const formatted = formatDecimalInput(canonical, maximumFractionDigits, allowNegative);
  const [editing, setEditing] = useState(false);
  const [dirty, setDirty] = useState(false);
  const [draft, setDraft] = useState(formatted);

  useEffect(() => {
    if (!editing || !dirty) setDraft(formatted);
  }, [dirty, editing, formatted]);

  const commitDraft = () => {
    const next = parseDecimalInput(draft, allowNegative, maximumFractionDigits);
    setEditing(false);
    setDirty(false);
    if (!sameNumber(next, parsed)) onValueChange(next);
    if (dirty) onCommit?.(next);
  };

  return <div className="relative">
    {kind === "currency" && <span className="pointer-events-none absolute left-3 top-1/2 z-10 -translate-y-1/2 font-medium text-muted-foreground">$</span>}
    <Input
      ref={ref}
      id={id}
      aria-label={ariaLabel}
      aria-invalid={invalid}
      placeholder={placeholder}
      className={cn(
        kind === "currency" && "pl-7",
        kind === "percent" && "pr-8",
        invalid && "border-destructive ring-1 ring-destructive/20",
        className,
      )}
      inputMode="decimal"
      value={editing ? draft : formatted}
      disabled={disabled}
      readOnly={readOnly}
      onFocus={(event) => {
        setEditing(true);
        setDirty(false);
        setDraft(formatted);
        event.currentTarget.select();
      }}
      onBlur={() => {
        if (commitMode === "blur") commitDraft();
        else {
          setEditing(false);
          setDirty(false);
          if (dirty) onCommit?.(parseDecimalInput(draft, allowNegative, maximumFractionDigits));
        }
      }}
      onChange={(event) => {
        const next = formatDecimalInput(event.target.value, maximumFractionDigits, allowNegative);
        setDirty(true);
        setDraft(next);
        if (commitMode === "change") onValueChange(parseDecimalInput(next, allowNegative, maximumFractionDigits));
      }}
      onKeyDown={(event) => {
        if (allowNegative && event.key === "-") {
          event.preventDefault();
          const unsigned = draft.startsWith("-") ? draft.slice(1) : draft;
          const next = draft.startsWith("-") ? unsigned : `-${unsigned}`;
          setEditing(true);
          setDirty(true);
          setDraft(next);
          if (commitMode === "change") onValueChange(parseDecimalInput(next, true, maximumFractionDigits));
        }
        onKeyDown?.(event);
      }}
    />
    {kind === "percent" && <span className="pointer-events-none absolute right-3 top-1/2 -translate-y-1/2 text-muted-foreground">%</span>}
  </div>;
});

function sameNumber(left: number | null, right: number | null): boolean {
  return left === right || (left !== null && right !== null && Math.abs(left - right) < 0.000001);
}
