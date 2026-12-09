"use client";

import * as React from "react";
import { Check, ChevronsUpDown, Loader2 } from "lucide-react";

import { cn } from "@/lib/utils";
import { Button } from "@/components/ui/button";
import {
  Command,
  CommandEmpty,
  CommandGroup,
  CommandInput,
  CommandItem,
  CommandList,
} from "@/components/ui/command";
import {
  Popover,
  PopoverContent,
  PopoverTrigger,
} from "@/components/ui/popover";

export interface SearchableSelectOption {
  label: string;
  value: string;
}

export interface SearchableSelectProps {
  options: SearchableSelectOption[];
  value?: string | string[];
  onChange: (value: string | string[]) => void;
  placeholder?: string;
  ariaLabel?: string;
  searchPlaceholder?: string;
  emptyMessage?: string;
  isLoading?: boolean;
  isMulti?: boolean;
  disabled?: boolean;
  wrapLabels?: boolean;
  showSelectionIndicator?: boolean;
  portalContainer?: HTMLElement;
  className?: string;
}

export function SearchableSelect({
  options,
  value,
  onChange,
  placeholder = "Seleccionar...",
  ariaLabel,
  searchPlaceholder = "Buscar...",
  emptyMessage = "Sin resultados.",
  isLoading = false,
  isMulti = false,
  disabled = false,
  wrapLabels = false,
  showSelectionIndicator = true,
  portalContainer,
  className,
}: SearchableSelectProps) {
  const [open, setOpen] = React.useState(false);

  const selectedValues = React.useMemo(() => {
    if (value === undefined) return [];
    return Array.isArray(value) ? value : [value];
  }, [value]);

  const displayLabel = React.useMemo(() => {
    if (selectedValues.length === 0) return placeholder;
    if (isMulti && selectedValues.length > 1) {
      return `${selectedValues.length} seleccionado(s)`;
    }
    const first = options.find((o) => o.value === selectedValues[0]);
    return first?.label ?? selectedValues[0];
  }, [selectedValues, options, placeholder, isMulti]);

  const handleSelect = (optionValue: string) => {
    if (isMulti) {
      const next = selectedValues.includes(optionValue)
        ? selectedValues.filter((v) => v !== optionValue)
        : [...selectedValues, optionValue];
      onChange(next);
    } else {
      onChange(optionValue);
      setOpen(false);
    }
  };

  const isSelected = (optionValue: string) =>
    selectedValues.includes(optionValue);

  return (
    <Popover modal={!portalContainer} open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button
          variant="outline"
          role="combobox"
          aria-label={ariaLabel}
          aria-expanded={open}
          disabled={disabled || isLoading}
          className={cn("w-full justify-between font-normal", className)}
        >
          <span className={wrapLabels ? "min-w-0 whitespace-normal break-words text-left" : "truncate"}>{displayLabel}</span>
          {isLoading ? (
            <Loader2 className="ml-2 h-4 w-4 shrink-0 animate-spin" />
          ) : (
            <ChevronsUpDown className="ml-2 h-4 w-4 shrink-0 opacity-50" />
          )}
        </Button>
      </PopoverTrigger>
      <PopoverContent className="w-[var(--radix-popover-trigger-width)] p-0" align="start" portalContainer={portalContainer}>
        <Command>
          <CommandInput placeholder={searchPlaceholder} />
          <CommandList>
            <CommandEmpty>{emptyMessage}</CommandEmpty>
            <CommandGroup>
              {options.map((option) => (
                <CommandItem
                  key={option.value}
                  value={option.value}
                  keywords={[option.label]}
                  className={!showSelectionIndicator && isSelected(option.value) ? "font-semibold" : undefined}
                  onSelect={() => handleSelect(option.value)}
                >
                  {showSelectionIndicator && <div
                    className={cn(
                      "mr-2 flex h-4 w-4 shrink-0 items-center justify-center rounded-sm border border-primary",
                      isSelected(option.value)
                        ? "bg-primary text-primary-foreground"
                        : "opacity-50 [&_svg]:invisible"
                    )}
                  >
                    <Check className="h-4 w-4" />
                  </div>}
                  <span className="min-w-0 break-words">{option.label}</span>
                </CommandItem>
              ))}
            </CommandGroup>
          </CommandList>
        </Command>
      </PopoverContent>
    </Popover>
  );
}
