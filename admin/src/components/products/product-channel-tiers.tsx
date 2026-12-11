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

type Row = ProductChannelTierChange & {key:string;name:string};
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
    rows: rows.map(row => ({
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
    })),
  };
}

export function ProductChannelTiers({businessId,productId,preparedCost,taxRate,draft,onChange,canReadCost}:{
  businessId:string; productId:string | null; preparedCost:number; taxRate:number;
  draft?:ProductChannelDraft; onChange:(value:ProductChannelDraft | undefined)=>void; canReadCost:boolean;
}) {
  const saved=useQuery({queryKey:["product-channel-tiers",businessId,productId],enabled:!!productId,
    queryFn:()=>priceSegmentsApi.productTiers(productId!),refetchOnWindowFocus:false});
  const cost=productId ? saved.data?.costBasisAmount ?? 0 : preparedCost;
  const original:Row[]=(saved.data?.rows ?? []).map(row=>({...row,key:row.originalItemId,name:row.channelName,
    inputMode:"SalePrice",remove:false,newChannelName:null}));
  const edits=draft?.businessId===businessId && draft.productId===productId ? draft.rows : [];
  const editsByKey = new Map(edits.map(row => [row.key, row]));
  const rows = [
    ...original.map(row => editsByKey.get(row.key) ?? row),
    ...edits.filter(row => !row.originalItemId),
  ].filter(row => !row.remove);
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
  return <section className="space-y-3 rounded-xl border bg-background p-5">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="font-semibold">Canales de precio por cantidad</h3>
      <Button type="button" size="sm" variant="outline" disabled={!!productId && !saved.isSuccess} onClick={add}>
        <Plus className="mr-1 size-4"/>Agregar escala</Button>
    </div>
    {productId && saved.isPending && <p role="status">Cargando escalas…</p>}
    {saved.isError && <Button type="button" variant="outline" onClick={()=>void saved.refetch()}>Reintentar carga de escalas</Button>}
    {rows.map(row=>{
      const price=row.inputMode==="Margin" && cost>0 && row.targetMarginPercent!=null && row.targetMarginPercent < 100
        ? previewPriceChannelSalePrice(cost,row.targetMarginPercent,taxRate) : row.amount;
      const margin=row.inputMode==="Margin" ? row.targetMarginPercent : cost>0 && price>0
        ? marginFromCostAndGrossSale(cost,price,taxRate) : row.targetMarginPercent;
      const target=row.autoUpdatePrice ? row.inputMode==="Margin" || editsByKey.has(row.key)
        ? margin : row.targetMarginPercent : null;
      return <div key={row.key} className="grid grid-cols-2 items-end gap-3 rounded-xl border p-3 lg:grid-cols-[minmax(10rem,2fr)_1fr_1fr_1fr_auto_auto]">
        <div className="col-span-2 space-y-1 lg:col-span-1"><span className="text-xs font-medium">Canal</span>
          <PagedEntitySelect queryKey={["product-tier-options",businessId]} pageSize={25} openOnTyping
            value={row.channelId ?? row.newChannelName ?? ""} selectedOption={row.name ? {value:row.channelId ?? row.name,label:row.name} : null}
            getOption={item=>({value:item.id,label:item.name})} loadPage={priceSegmentsApi.tierOptions}
            ariaLabel="Canal de precios por cantidad" searchPlaceholder="Buscar canal" disabled={!!row.originalItemId}
            onChange={(id,option)=>edit(row,{channelId:id,name:option.label,newChannelName:null})}
            onCreateOption={name=>edit(row,{channelId:null,newChannelName:name,name})}/>
        </div>
        <label className="space-y-1 text-xs font-medium">Desde
          <FormattedNumberInput value={row.minimumQuantity} onValueChange={value=>edit(row,{minimumQuantity:value ?? 0})}/></label>
        <label className="space-y-1 text-xs font-medium">Precio con IVA
          <FormattedNumberInput kind="currency" value={price} onValueChange={value=>edit(row,{inputMode:"SalePrice",amount:value ?? 0})}/></label>
        {canReadCost && <label className="space-y-1 text-xs font-medium">Margen %
          <FormattedNumberInput kind="percent" disabled={cost<=0} value={margin ?? ""} onValueChange={value=>edit(row,{inputMode:"Margin",targetMarginPercent:value})}/></label>}
        <label className="flex items-center gap-2 py-2 text-sm"><Checkbox disabled={!canReadCost || cost<=0} checked={row.autoUpdatePrice}
          onCheckedChange={checked=>edit(row,{autoUpdatePrice:checked===true})}/>Sincronizar</label>
        <Button type="button" size="icon" variant="ghost" aria-label={"Retirar escala de "+(row.name || "canal")}
          onClick={()=>row.originalItemId ? edit(row,{remove:true}) : put(edits.filter(edit=>edit.key!==row.key))}><Trash2 className="size-4"/></Button>
        {canReadCost && target!=null && target>=0 && target<100 && preparedCost>0 && preparedCost!==cost &&
          <p className="col-span-full text-xs text-muted-foreground">Al guardar {formatCurrency(price)} · Al publicar {formatCurrency(previewPriceChannelSalePrice(preparedCost,target,taxRate))}</p>}
      </div>;
    })}
  </section>;
}
