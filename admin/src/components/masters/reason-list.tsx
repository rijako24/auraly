"use client";

import { useState } from "react";
import { Pencil, Search } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Switch } from "@/components/ui/switch";

export function ReasonList<T extends { name: string; isActive: boolean }>({
  items, itemKey, onSelect, disabled,
}: {
  items: readonly T[];
  itemKey: (item: T) => string;
  onSelect: (item: T) => void;
  disabled: boolean;
}) {
  const [search, setSearch] = useState("");
  const [showInactive, setShowInactive] = useState(false);
  const term = search.trim().toLocaleLowerCase("es");
  const rows = items.filter(item => (showInactive || item.isActive) && item.name.toLocaleLowerCase("es").includes(term));
  return <Card className="min-w-0">
    <CardHeader className="flex-row flex-wrap items-center justify-between gap-3">
      <CardTitle>Motivos</CardTitle>
    </CardHeader>
    <CardContent className="space-y-3">
      <div className="flex flex-col gap-3 sm:flex-row">
        <div className="relative min-w-0 flex-1">
          <Search className="absolute left-3 top-2.5 size-4 text-muted-foreground" aria-hidden />
          <Input className="pl-9" value={search} onChange={event => setSearch(event.target.value)}
            placeholder="Buscar motivo" aria-label="Buscar motivo" />
        </div>
        <label className="flex items-center gap-2 text-sm">
          <Switch checked={showInactive} onCheckedChange={setShowInactive} />Mostrar inactivos
        </label>
      </div>
      {rows.map(item => <button type="button" key={itemKey(item)} onClick={() => onSelect(item)} disabled={disabled}
        className="flex w-full items-center gap-3 rounded-xl border p-3 text-left hover:bg-muted/40">
        <span className="min-w-0 flex-1">
          <strong className="block break-words">{item.name}</strong>
        </span>
        {!item.isActive && <Badge variant="secondary">Inactivo</Badge>}
        <Pencil className="size-4 shrink-0" aria-hidden />
      </button>)}
      {!rows.length && <p className="py-4 text-center text-sm text-muted-foreground">No hay motivos que coincidan.</p>}
    </CardContent>
  </Card>;
}
