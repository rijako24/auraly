"use client";

import { useEffect, useMemo, useRef, useState, type UIEvent } from "react";
import { useInfiniteQuery } from "@tanstack/react-query";
import { Check, ChevronsUpDown, Loader2, X } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Command, CommandEmpty, CommandInput, CommandItem, CommandList } from "@/components/ui/command";
import { Popover, PopoverContent, PopoverTrigger } from "@/components/ui/popover";
import { cn } from "@/lib/utils";

export interface PagedEntityOption {
  value: string;
  label: string;
  description?: string | null;
}

export interface PagedEntityPage<T> {
  items: T[];
  page: number;
  totalPages: number;
  totalCount: number;
}

export function PagedEntitySelect<T>({
  queryKey,
  value,
  onChange,
  loadPage,
  getOption,
  selectedOption,
  leadingOptions = [],
  placeholder = "Selecciona",
  ariaLabel,
  searchPlaceholder = "Buscar por nombre o identificación…",
  emptyMessage = "No hay resultados.",
  disabled = false,
  preload = false,
  autoSelectSingle = false,
  openOnTyping = false,
  pageSize = 10,
  className,
  contentClassName,
  wrapLabels = false,
  onClear,
  values,
  selectedOptions = [],
  onValuesChange,
  onSelectionComplete,
  onCreateOption,
}: {
  queryKey: readonly unknown[];
  value: string;
  onChange: (value: string, option: PagedEntityOption, item?: T) => void;
  loadPage: (search: string, page: number, pageSize: number) => Promise<PagedEntityPage<T>>;
  getOption: (item: T) => PagedEntityOption | null;
  selectedOption?: PagedEntityOption | null;
  leadingOptions?: PagedEntityOption[];
  placeholder?: string;
  ariaLabel?: string;
  searchPlaceholder?: string;
  emptyMessage?: string;
  disabled?: boolean;
  preload?: boolean;
  autoSelectSingle?: boolean;
  openOnTyping?: boolean;
  pageSize?: number;
  className?: string;
  contentClassName?: string;
  wrapLabels?: boolean;
  onClear?: () => void;
  values?: string[];
  selectedOptions?: PagedEntityOption[];
  onValuesChange?: (values: string[], options: PagedEntityOption[]) => void;
  onCreateOption?: (name: string) => void;
  onSelectionComplete?: (trigger: HTMLButtonElement) => boolean;
}) {
  const [open, setOpen] = useState(false);
  const triggerRef = useRef<HTMLButtonElement>(null);
  const selectionMade = useRef(false);
  const [search, setSearch] = useState("");
  const [debouncedSearch, setDebouncedSearch] = useState("");
  const waitingForSearch = search.trim() !== debouncedSearch;
  useEffect(() => {
    const timeout = window.setTimeout(() => setDebouncedSearch(search.trim()), 100);
    return () => window.clearTimeout(timeout);
  }, [search]);

  const query = useInfiniteQuery({
    queryKey: [...queryKey, debouncedSearch, pageSize],
    queryFn: ({ pageParam }) => loadPage(debouncedSearch, pageParam, pageSize),
    initialPageParam: 1,
    getNextPageParam: page => page.page < page.totalPages ? page.page + 1 : undefined,
    enabled: (open || preload) && !disabled && (!openOnTyping || !waitingForSearch),
    staleTime: 5 * 60 * 1000,
  });
  const loading = query.isLoading || (openOnTyping && waitingForSearch);
  useEffect(() => {
    const firstPage = query.data?.pages[0];
    if (!autoSelectSingle || disabled || value || search.trim() || debouncedSearch || !query.isSuccess || firstPage?.totalCount !== 1 || firstPage.items.length !== 1) return;
    const item = firstPage.items[0], option = getOption(item);
    if (option) onChange(option.value, option, item);
  }, [autoSelectSingle, disabled, value, search, debouncedSearch, query.isSuccess, query.data, getOption, onChange]);
  const entries = useMemo(() => {
    const values = new Map<string, { option: PagedEntityOption; item?: T }>();
    for (const item of query.data?.pages.flatMap(page => page.items) ?? []) {
      const option = getOption(item);
      if (option) values.set(option.value, { option, item });
    }
    for (const option of leadingOptions) values.set(option.value, { option });
    if (selectedOption && !(openOnTyping && search.trim()) && !values.has(selectedOption.value))
      values.set(selectedOption.value, { option: selectedOption });
    for (const option of selectedOptions) if (!values.has(option.value)) values.set(option.value, { option });
    return [...values.values()];
  }, [getOption, leadingOptions, openOnTyping, query.data, search, selectedOption, selectedOptions]);
  const selected = entries.find(entry => entry.option.value === value)?.option ?? selectedOption;
  const total = query.data?.pages[0]?.totalCount ?? 0;

  function onScroll(event: UIEvent<HTMLDivElement>) {
    if (openOnTyping && (loading || query.isError)) return;
    const element = event.currentTarget;
    if (element.scrollHeight - element.scrollTop - element.clientHeight < 80 && query.hasNextPage && !query.isFetchingNextPage)
      void query.fetchNextPage();
  }

  return <Popover modal open={open} onOpenChange={setOpen}>
    <div className="relative">
    <PopoverTrigger asChild>
      <Button ref={triggerRef} type="button" variant="outline" role="combobox" aria-label={ariaLabel} aria-expanded={open} disabled={disabled}
        onKeyDown={event => {
          if (!openOnTyping || open || event.ctrlKey || event.metaKey || event.altKey ||
            event.nativeEvent.isComposing || event.key.length !== 1 || event.key === " ") return;
          event.preventDefault();
          setSearch(event.key);
          setOpen(true);
        }}
        className={cn("relative w-full justify-start font-normal", onClear ? "pr-16" : "pr-10", wrapLabels && "h-auto min-h-9 whitespace-normal", className)}>
        <span className={cn("min-w-0 text-left", wrapLabels ? "flex-1 whitespace-normal [overflow-wrap:anywhere]" : "truncate")}>{values ? (values.length ? `${values.length} ${values.length===1?"seleccionado":"seleccionados"}` : placeholder) : selected?.label ?? placeholder}</span>
        <ChevronsUpDown className="absolute right-3 top-1/2 h-4 w-4 -translate-y-1/2 opacity-50"/>
      </Button>
    </PopoverTrigger>
    {onClear && !disabled && <button type="button" aria-label={`Quitar selección de ${ariaLabel ?? "tercero"}`} className="absolute right-9 top-1/2 -translate-y-1/2 rounded p-1 text-muted-foreground hover:bg-muted hover:text-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring" onClick={()=>{setOpen(false);onClear()}}><X className="h-4 w-4"/></button>}
    </div>
    <PopoverContent className={cn("w-[var(--radix-popover-trigger-width)] p-0", contentClassName)} align="start" portalContainer={triggerRef.current?.closest<HTMLElement>("[role='dialog']") ?? undefined}
      onCloseAutoFocus={event => {
        if (selectionMade.current && triggerRef.current && onSelectionComplete?.(triggerRef.current)) event.preventDefault();
        selectionMade.current = false;
      }}>
      <Command shouldFilter={false}>
        <CommandInput
          value={search}
          onValueChange={setSearch}
          placeholder={searchPlaceholder}
          isLoading={waitingForSearch || query.isFetching}
        />
        <CommandList onScroll={onScroll} aria-multiselectable={values ? true : undefined}>
          {loading && <div className="flex items-center gap-2 p-4 text-sm text-muted-foreground"><Loader2 className="h-4 w-4 animate-spin"/>Buscando…</div>}
          {query.isError && <div className="p-4 text-sm text-destructive">No fue posible consultar. <button className="underline" onClick={() => void query.refetch()}>Reintentar</button></div>}
          {!loading && !query.isError && entries.length === 0 && <CommandEmpty>{emptyMessage}</CommandEmpty>}
          {!loading && !query.isError && entries.length > 0 && <div className="px-3 py-2 text-xs text-muted-foreground">{Math.min(entries.length, total).toLocaleString("es-CO")} de {total.toLocaleString("es-CO")}</div>}
          {!(openOnTyping && (loading || query.isError)) && entries.map(({ option, item }) => <CommandItem key={option.value} value={option.value} onSelect={() => {
            if(values && onValuesChange){const next=values.includes(option.value)?values.filter(id=>id!==option.value):[...values,option.value];onValuesChange(next,entries.filter(entry=>next.includes(entry.option.value)).map(entry=>entry.option));return;}
            if(item||option.value!==value)onChange(option.value, option, item); selectionMade.current = true; setOpen(false);
          }} aria-selected={values?.includes(option.value)} className="items-start">
            <Check className={cn("mr-2 mt-0.5 h-4 w-4 shrink-0", (values ? values.includes(option.value) : value === option.value) ? "opacity-100" : "opacity-0")}/>
            <span className={cn("min-w-0", wrapLabels && "flex-1")}><span className={cn("block", wrapLabels ? "whitespace-normal [overflow-wrap:anywhere]" : "truncate")}>{option.label}</span>{option.description && <small className={cn("block text-muted-foreground", wrapLabels ? "whitespace-normal [overflow-wrap:anywhere]" : "truncate")}>{option.description}</small>}</span>
          </CommandItem>)}
          {onCreateOption && search.trim() && search.trim().length <= 120 && query.isSuccess && !waitingForSearch &&
            !query.isFetching && !query.hasNextPage && !entries.some(({option}) =>
              option.label.localeCompare(search.trim(),"es",{sensitivity:"base"}) === 0) &&
            <CommandItem value={"create:" + search.trim()} onSelect={() => {
              onCreateOption(search.trim()); setOpen(false); setSearch("");
            }}>Crear «{search.trim()}»</CommandItem>}
          {query.hasNextPage && !(openOnTyping && (loading || query.isError)) && <Button type="button" variant="ghost" className="w-full" disabled={query.isFetchingNextPage} onClick={() => void query.fetchNextPage()}>{query.isFetchingNextPage && <Loader2 className="mr-2 h-4 w-4 animate-spin"/>}Cargar {pageSize} más</Button>}
        </CommandList>
      </Command>
    </PopoverContent>
  </Popover>;
}
