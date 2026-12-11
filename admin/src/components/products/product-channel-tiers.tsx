"use client";

import { useQuery } from "@tanstack/react-query";
import { Plus, Trash2 } from "lucide-react";
import { PagedEntitySelect } from "@/components/forms/paged-entity-select";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { marginFromCostAndGrossSale, previewPriceChannelSalePrice } from "@/lib/product-pricing-calculator";
import { formatCurrency } from "@/lib/utils";
import { priceSegmentsApi, type ProductChannelTierChange } from "@/services/api/price-segments";

type Row = ProductChannelTierChange & {key:string;name:string;originalChannelId?:string};
export interface ProductChannelDraft {
  businessId:string; productId:string | null; operationId:string; rows:Row[];
}

export function channelChanges(draft:ProductChannelDraft | undefined,businessId:string,productId:string | null) {
  if (!draft) return undefined;
  if (draft.businessId !== businessId || draft.productId !== productId)
    throw new Error("Cambió la sede o el producto. Vuelve a abrir la ficha.");
  const rows=draft.rows.filter(row => row.channelId || row.newChannelName || row.amount || row.targetMarginPercent || row.minimumQuantity !== 1 || row.autoUpdatePrice);
  if (!rows.length) return undefined;
  for (const row of rows) {
    if (!row.remove && (!(row.channelId || row.newChannelName) || row.minimumQuantity <= 0 ||
      (row.inputMode === "Margin" ? row.targetMarginPercent == null || row.targetMarginPercent < 0 || row.targetMarginPercent >= 100 : row.amount <= 0)))
      throw new Error("Completa el canal, la cantidad mínima y el precio o margen de cada escala.");
  }
  return {
    operationId: draft.operationId,
    rows: rows.flatMap((row): ProductChannelTierChange[] => {
      const change:ProductChannelTierChange = {
        channelId: row.channelId,
        newChannelName: row.newChannelName,
        minimumQuantity: row.minimumQuantity,
        amount: row.amount,
        targetMarginPercent: row.targetMarginPercent,
        autoUpdatePrice: row.autoUpdatePrice,
        inputMode: row.inputMode,
        originalItemId: row.originalItemId,
        originalVersion: row.originalVersion,
        remove: row.remove,
      };
      if (!row.originalItemId || !row.originalChannelId || row.originalChannelId === row.channelId) return [change];
      const retire = {...change, channelId:row.originalChannelId, newChannelName:null, remove:true};
      return row.remove ? [retire] : [retire, {...change, originalItemId:null, originalVersion:null}];
    }),
  };
}

function useProductChannelTiers(businessId:string | null | undefined, productId:string | null) {
  return useQuery({queryKey:["product-channel-tiers",businessId,productId],enabled:!!businessId && !!productId,
    queryFn:()=>priceSegmentsApi.productTiers(productId!),refetchOnWindowFocus:false});
}

export function ProductChannelTierGrid({businessId,productId,canReadCost}:{businessId?:string | null;productId:string;canReadCost:boolean}) {
  const saved=useProductChannelTiers(businessId,productId);
  const rows=saved.data?.rows ?? [];
  return <section aria-label="Canales de precio por cantidad" className="space-y-3 rounded-xl border bg-background p-5">
    <h3 className="font-semibold">Canales de precio por cantidad</h3>
    {saved.isPending ? <p role="status" className="text-sm text-muted-foreground">Cargando escalas…</p> :
      saved.isError ? <Button type="button" variant="outline" onClick={()=>void saved.refetch()}>Reintentar carga de escalas</Button> :
      rows.length === 0 ? <p className="text-sm text-muted-foreground">Sin escalas para esta sede.</p> :
      <div className="overflow-x-auto"><table className="w-full text-left text-sm">
        <thead className="text-xs text-muted-foreground"><tr><th scope="col" className="py-2">Canal</th>
          <th scope="col" className="px-2 text-right">Desde</th><th scope="col" className="px-2 text-right">Precio con IVA</th>
          {canReadCost && <th scope="col" className="px-2 text-right">Margen objetivo</th>}<th scope="col" className="pl-2">Actualización</th></tr></thead>
        <tbody>{rows.map(row=><tr key={row.originalItemId} className="border-t">
          <th scope="row" className="py-2 font-medium">{row.channelName}</th>
          <td className="px-2 text-right tabular-nums">{row.minimumQuantity.toLocaleString("es-CO",{maximumFractionDigits:6})}</td>
          <td className="whitespace-nowrap px-2 text-right tabular-nums">{formatCurrency(row.amount,"COP",4)}</td>
          {canReadCost && <td className="px-2 text-right tabular-nums">{row.targetMarginPercent == null ? "—" : row.targetMarginPercent.toLocaleString("es-CO",{maximumFractionDigits:6})+" %"}</td>}
          <td className="pl-2">{row.autoUpdatePrice ? "Sincronizado" : "Fijo"}</td></tr>)}</tbody>
      </table></div>}
  </section>;
}

export function ProductChannelTiers({businessId,productId,preparedCost,taxRate,draft,onChange,canReadCost}:{
  businessId:string; productId:string | null; preparedCost?:number; taxRate:number;
  draft?:ProductChannelDraft; onChange:(value:ProductChannelDraft | undefined)=>void; canReadCost:boolean;
}) {
  const saved=useProductChannelTiers(businessId,productId);
  const cost=(productId ? saved.data?.costBasisAmount : preparedCost) ?? 0;
  const original:Row[]=(saved?.data?.rows ?? []).map(row=>({...row,key:row.originalItemId,name:row.channelName,
    inputMode:"SalePrice",remove:false,newChannelName:null}));
  const edits=draft?.businessId===businessId && draft.productId===productId ? draft.rows : [];
  const editsByKey = new Map(edits.map(row => [row.key, row]));
  const rows = [
    ...original.map(savedRow => {
      const row = editsByKey.get(savedRow.key) ?? savedRow;
      return { row, savedAmount: row.channelId === savedRow.channelId ? savedRow.amount : null };
    }),
    ...edits.filter(row => !row.originalItemId).map(row => ({ row, savedAmount: null })),
  ].filter(({ row }) => !row.remove);
  function put(next:Row[]) {
    onChange(next.length ? {businessId,productId,operationId:crypto.randomUUID(),rows:next} : undefined);
  }
  function edit(row:Row,patch:Partial<Row>) {
    const updated={...row,...patch};
    put(edits.some(item=>item.key===row.key) ? edits.map(item=>item.key===row.key ? updated : item) : [...edits,updated]);
  }
  function add() {
    put([...edits,{key:crypto.randomUUID(),name:"",channelId:null,newChannelName:null,minimumQuantity:1,amount:0,
      targetMarginPercent:null,autoUpdatePrice:false,inputMode:"SalePrice",originalItemId:null,originalVersion:null,remove:false}]);
  }
  const columns = canReadCost
    ? "md:grid-cols-[minmax(9rem,2fr)_minmax(4rem,.6fr)_minmax(6rem,1fr)_minmax(5rem,.8fr)_5rem_2rem]"
    : "md:grid-cols-[minmax(9rem,2fr)_minmax(4rem,.6fr)_minmax(6rem,1fr)_5rem_2rem]";
  return <section aria-label="Editar escalas por cantidad" className="space-y-2 rounded-xl border bg-background p-3 sm:p-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="font-semibold">Canales de precio por cantidad</h3>
      <Button type="button" size="sm" variant="outline" disabled={!!productId && !saved?.isSuccess} onClick={add}>
        <Plus className="mr-1 size-4"/>Agregar escala</Button>
    </div>
    {productId && saved?.isPending && <p role="status">Cargando escalas…</p>}
    {saved?.isError && <Button type="button" variant="outline" onClick={()=>void saved.refetch()}>Reintentar carga de escalas</Button>}
    {rows.length > 0 && canReadCost && cost > 0 && preparedCost != null && preparedCost > 0 && preparedCost !== cost &&
      <p className="text-xs text-muted-foreground">Costo base del canal <strong>{formatCurrency(cost,"COP",4)}</strong>
        {" · "}Base al publicar <strong>{formatCurrency(preparedCost,"COP",4)}</strong></p>}
    {rows.length>0 && <div className="divide-y rounded-lg border">
    <div aria-hidden="true" className={`hidden items-center gap-2 rounded-t-lg bg-muted/50 px-2 py-1.5 text-xs font-medium text-muted-foreground md:grid ${columns}`}>
      <span>Canal</span><span>Desde</span><span>Precio con IVA</span>{canReadCost && <span>Margen %</span>}<span>Sincronizar</span>
    </div>
    {rows.map(({ row, savedAmount })=>{
      const price=row.inputMode==="Margin" && cost>0 && row.targetMarginPercent!=null && row.targetMarginPercent < 100
        ? previewPriceChannelSalePrice(cost,row.targetMarginPercent,taxRate) : row.amount;
      const margin=row.inputMode==="Margin" ? row.targetMarginPercent : cost>0 && price>0
        ? marginFromCostAndGrossSale(cost,price,taxRate,6) : row.targetMarginPercent;
      const target=editsByKey.has(row.key) ? margin : row.targetMarginPercent;
      return <div key={row.key} className={`grid grid-cols-3 items-end gap-x-2 gap-y-1.5 px-2 py-2 md:items-center md:py-1 ${columns}`}>
        <div className="col-span-full min-w-0 md:col-span-1"><span className="text-xs font-medium md:sr-only">Canal</span>
          <PagedEntitySelect className="h-9 md:h-8" queryKey={["product-tier-options",businessId]} pageSize={25} openOnTyping
            value={row.channelId ?? row.newChannelName ?? ""} selectedOption={row.name ? {value:row.channelId ?? row.name,label:row.name} : null}
            getOption={item=>({value:item.id,label:item.name})} loadPage={priceSegmentsApi.tierOptions}
            ariaLabel="Canal de precios por cantidad" searchPlaceholder="Buscar canal"
            onChange={(id,option)=>edit(row,{originalChannelId:row.originalChannelId ?? row.channelId ?? undefined,channelId:id,name:option.label,newChannelName:null})}
            onCreateOption={name=>edit(row,{originalChannelId:row.originalChannelId ?? row.channelId ?? undefined,channelId:null,newChannelName:name,name})}/>
        </div>
        <label className="min-w-0 text-xs"><span className="md:sr-only">Desde</span>
          <FormattedNumberInput className="h-9 md:h-8" value={row.minimumQuantity} onValueChange={value=>edit(row,{minimumQuantity:value ?? 0})}/></label>
        <label className="min-w-0 text-xs"><span className="md:sr-only">Precio con IVA</span>
          <FormattedNumberInput className="h-9 md:h-8" kind="currency" value={price} onValueChange={value=>edit(row,{inputMode:"SalePrice",amount:value ?? 0})}/></label>
        {canReadCost && <label className="min-w-0 text-xs"><span className="md:sr-only">Margen %</span>
          <FormattedNumberInput className="h-9 md:h-8" kind="percent" disabled={cost<=0} value={margin ?? ""} onValueChange={value => edit(row, value === null
            ? { inputMode: "SalePrice", amount: savedAmount ?? row.amount, targetMarginPercent: null }
            : { inputMode: "Margin", targetMarginPercent: value })}/></label>}
        <label className="col-span-2 flex min-h-9 items-center gap-2 text-xs md:col-span-1 md:justify-center"><Checkbox disabled={!canReadCost || cost<=0} checked={row.autoUpdatePrice}
          onCheckedChange={checked=>edit(row,{autoUpdatePrice:checked===true})}/><span className="md:sr-only">Sincronizar</span></label>
        <Button className="justify-self-end" type="button" size="icon" variant="ghost" aria-label={"Retirar escala de "+(row.name || "canal")}
          onClick={()=>row.originalItemId ? edit(row,{remove:true}) : put(edits.filter(edit=>edit.key!==row.key))}><Trash2 className="size-4"/></Button>
        {canReadCost && row.autoUpdatePrice && target!=null && target>=0 && target<100 && preparedCost!=null && preparedCost>0 && preparedCost!==cost &&
          <p className="col-span-full text-xs text-muted-foreground">Precio del canal al publicar <strong>{formatCurrency(previewPriceChannelSalePrice(preparedCost,target,taxRate))}</strong></p>}
      </div>;
    })}</div>}
  </section>;
}
