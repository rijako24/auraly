"use client";

import Link from "next/link";
import { useEffect, useMemo, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowDown, ArrowLeft, ArrowUp, ArrowUpRight, Check, Copy, Eye,
  Monitor, QrCode, Save, Smartphone, Trash2 } from "lucide-react";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Dialog, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { PublicRestaurantMenu } from "@/components/restaurant/public-restaurant-menu";
import { ProductPicker } from "@/components/products/product-picker";
import { compactRestaurantMenuCode } from "@/lib/restaurant-links";
import { businessesApi } from "@/services/api/businesses";
import { restaurantDigitalMenuApi, type RestaurantDigitalMenuSelectedProduct, type RestaurantMenuOptionGroup } from
  "@/services/api/restaurant-digital-menu";
import { useBusinessContextStore } from "@/stores/business-context-store";

type OptionsDraft = {
  productId: string;
  groups: RestaurantMenuOptionGroup[];
  productNames: Record<string, string>;
};

export default function RestaurantDigitalMenuSettingsPage() {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const allowedBusinesses = useBusinessContextStore((state) => state.businesses);
  const queryClient = useQueryClient();
  const business = useQuery({
    queryKey: ["restaurant-digital-menu-business", businessId],
    queryFn: () => businessesApi.getById(businessId!),
    enabled: !!businessId,
  });
  const isRestaurant = business.data?.pointOfSaleMode === "RestaurantBar";
  const query = useQuery({
    queryKey: ["restaurant-digital-menu", businessId],
    queryFn: restaurantDigitalMenuApi.configuration,
    enabled: !!businessId && isRestaurant,
  });
  const sharedFromAnotherSite = Boolean(query.data?.contentBusinessId && query.data.contentBusinessId !== businessId);
  const availableSites = useQuery({
    queryKey: ["restaurant-menu-assignment-sites", businessId],
    queryFn: () => businessesApi.list(),
    enabled: !!isRestaurant && allowedBusinesses.length > 1 && !sharedFromAnotherSite,
  });
  const otherRestaurantSites = availableSites.data?.items.filter(site =>
    site.businessId !== businessId && site.isActive && site.pointOfSaleMode === "RestaurantBar" &&
    allowedBusinesses.some(allowed => allowed.businessId === site.businessId)) ?? [];
  const [title, setTitle] = useState("");
  const [introduction, setIntroduction] = useState("");
  const [coverFile, setCoverFile] = useState<File | null>(null);
  const [coverPreview, setCoverPreview] = useState<string | null>(null);
  const [clearCover, setClearCover] = useState(false);
  const [published, setPublished] = useState(false);
  const [acceptPickup, setAcceptPickup] = useState(false);
  const [acceptDelivery, setAcceptDelivery] = useState(false);
  const [selectedProducts, setSelectedProducts] = useState<RestaurantDigitalMenuSelectedProduct[]>([]);
  const [siteBusinessIds, setSiteBusinessIds] = useState<string[]>([]);
  const [saving, setSaving] = useState(false);
  const [copied, setCopied] = useState<"menu" | "orders" | null>(null);
  const [previewOpen, setPreviewOpen] = useState(false);
  const [previewMode, setPreviewMode] = useState<"phone" | "desktop">("phone");
  const [optionsDraft, setOptionsDraft] = useState<OptionsDraft | null>(null);
  const [selectedOptionNames, setSelectedOptionNames] = useState<Record<string, string>>({});
  const editingOptions = selectedProducts.find(product => product.productId === optionsDraft?.productId);
  useEffect(() => {
    setPreviewOpen(false); setOptionsDraft(null); setSelectedOptionNames({}); setCoverFile(null); setClearCover(false);
  }, [businessId]);
  useEffect(() => {
    if (!coverFile) { setCoverPreview(null); return; }
    const url = URL.createObjectURL(coverFile);
    setCoverPreview(url);
    return () => URL.revokeObjectURL(url);
  }, [coverFile]);
  useEffect(() => {
    if (!isRestaurant || !query.isFetched) return;
    setTitle(query.data?.title ?? "Mi restaurante");
    setIntroduction(query.data?.introduction ?? "");
    setPublished(query.data?.isPublished ?? false);
    setAcceptPickup(query.data?.acceptPickupOrders ?? false);
    setAcceptDelivery(query.data?.acceptDeliveryOrders ?? false);
    setSelectedProducts(query.data?.products ?? []);
    setSiteBusinessIds(query.data?.siteBusinessIds ?? (businessId ? [businessId] : []));
  }, [businessId, isRestaurant, query.isFetched, query.data]);
  const compactCode = query.data?.publicCode ? compactRestaurantMenuCode(query.data.publicCode) : null;
  const origin = typeof window !== "undefined" ? window.location.origin : "";
  const menuLink = compactCode && origin ? `${origin}/m/${compactCode}` : "";
  const ordersLink = compactCode && origin ? `${origin}/p/${compactCode}` : "";

  async function copyLink(type: "menu" | "orders", url: string) {
    try {
      await navigator.clipboard.writeText(url);
      setCopied(type);
      toast.success("Enlace copiado");
    } catch {
      toast.error("No se pudo copiar el enlace.");
    }
  }

  async function save() {
    if (!businessId || !isRestaurant || !title.trim() || saving || sharedFromAnotherSite) return;
    if (published && !selectedProducts.length) {
      toast.error("Selecciona al menos un producto antes de publicar el menú.");
      return;
    }
    setSaving(true);
    try {
      const cover = coverFile ? await restaurantDigitalMenuApi.uploadCover(coverFile) : null;
      const next = await restaurantDigitalMenuApi.save({
        title: title.trim(), introduction: introduction.trim() || null,
        isPublished: published, rowVersion: query.data?.rowVersion ?? null,
        acceptPickupOrders: published && acceptPickup,
        acceptDeliveryOrders: published && acceptDelivery,
        coverMediaRef: cover?.coverMediaRef,
        clearCover,
        siteBusinessIds,
        products: selectedProducts.map((product) => ({
          productId: product.productId,
          publicDescription: product.publicDescription?.trim() || null,
          optionGroups: product.optionGroups,
        })),
      });
      queryClient.setQueryData(["restaurant-digital-menu", businessId], next);
      setSelectedOptionNames({});
      setCoverFile(null);
      setClearCover(false);
      toast.success(next.isPublished ? "Menú publicado" : "Menú guardado como privado");
    } catch (error) {
      toast.error(error instanceof Error ? error.message :
        "No se pudo guardar el menú.");
    } finally { setSaving(false); }
  }

  function moveProduct(index: number, direction: -1 | 1) {
    const target = index + direction;
    if (target < 0 || target >= selectedProducts.length) return;
    setSelectedProducts((current) => {
      const moved = [...current];
      [moved[index], moved[target]] = [moved[target], moved[index]];
      return moved;
    });
  }

  function setOptionGroups(next: (current: RestaurantMenuOptionGroup[]) => RestaurantMenuOptionGroup[]) {
    setOptionsDraft(current => current ? { ...current, groups: next(current.groups) } : null);
  }

  function applyOptions() {
    if (!optionsDraft) return;
    const groups = optionsDraft.groups.filter(group => group.productIds.length > 0);
    if (groups.some(group => !group.name.trim() || !Number.isInteger(group.minimum) || !Number.isInteger(group.maximum) ||
      group.minimum < 0 || group.maximum < Math.max(1, group.minimum) || group.maximum > group.productIds.length)) {
      toast.error("Revisa el nombre y las cantidades de los grupos que tienen productos.");
      return;
    }
    setSelectedProducts(current => current.map(product => product.productId === optionsDraft.productId
      ? { ...product, optionGroups: groups } : product));
    setSelectedOptionNames(current => ({ ...current, ...optionsDraft.productNames }));
    setOptionsDraft(null);
  }

  function removeProduct(productId: string) {
    setSelectedProducts(current => current.filter(item => item.productId !== productId));
  }

  const configuredOptions = query.data?.optionProducts;
  const configuredOptionNames = useMemo(() => {
    const names = new Map(selectedProducts.map(product => [product.productId, product.productName]));
    configuredOptions?.forEach(product => names.set(product.productId, product.name));
    return names;
  }, [configuredOptions, selectedProducts]);

  return <div className="mx-auto max-w-5xl space-y-6 pb-12">
    <Link href="/dashboard/restaurant" className="inline-flex items-center gap-2 text-sm text-muted-foreground hover:text-primary"><ArrowLeft className="h-4 w-4"/>Restaurante y Bar</Link>
    <header><p className="text-xs font-bold uppercase tracking-[.2em] text-primary">Tu escaparate público</p>
      <h1 className="mt-2 text-3xl font-bold">Menú digital</h1>
      <p className="mt-2 text-muted-foreground">Elige qué productos mostrar. Sus precios y fotos se actualizan desde el catálogo de esta sede.</p></header>
    {!businessId && <p className="rounded-2xl border p-5">Selecciona una sede para configurar su menú.</p>}
    {businessId && business.isLoading && <div className="h-96 animate-pulse rounded-[2rem] bg-muted"/>}
    {businessId && business.isError && <div role="alert" className="rounded-2xl border p-5">No pudimos verificar la sede seleccionada. <Button variant="link" onClick={() => void business.refetch()}>Reintentar</Button></div>}
    {businessId && business.data && !isRestaurant && <div role="alert" className="rounded-2xl border border-amber-300/60 bg-amber-50 p-6 text-amber-950 dark:bg-amber-950/30 dark:text-amber-100"><h2 className="text-lg font-bold">Selecciona una sede Restaurante y Bar</h2><p className="mt-2 text-sm">{business.data.name} está configurada como Venta directa. Cambia la sede en el selector de arriba para diseñar y previsualizar su menú digital.</p></div>}
    {businessId && isRestaurant && query.isLoading && <div className="h-96 animate-pulse rounded-[2rem] bg-muted"/>}
    {businessId && isRestaurant && query.isError && <div role="alert" className="rounded-2xl border p-5">No pudimos cargar el menú. <Button variant="link" onClick={() => void query.refetch()}>Reintentar</Button></div>}
    {businessId && isRestaurant && !query.isLoading && !query.isError && <div className="grid gap-5 lg:grid-cols-[minmax(0,1fr)_320px]">
      <section className="rounded-[2rem] border bg-card p-5 shadow-sm sm:p-7">
        <h2 className="text-xl font-semibold">Presentación</h2>
        <label className="mt-6 block text-sm font-medium">Nombre del menú<Input className="mt-2 h-12" maxLength={100} value={title} onChange={(event) => setTitle(event.target.value)} placeholder="Ej. La Casona · Cocina y Bar"/></label>
        <label className="mt-5 block text-sm font-medium">Mensaje de bienvenida<textarea className="mt-2 min-h-28 w-full resize-y rounded-xl border bg-background p-3 text-base outline-none focus-visible:ring-2 focus-visible:ring-primary" maxLength={500} value={introduction} onChange={(event) => setIntroduction(event.target.value)} placeholder="Cuéntales qué hace especial tu cocina."/></label>
        <div className="mt-5 space-y-2">
          <label className="block text-sm font-medium" htmlFor="restaurant-menu-cover">Foto de portada</label>
          <Input id="restaurant-menu-cover" type="file" accept="image/jpeg,image/png,image/webp" disabled={saving}
            onChange={event => {
              const file = event.currentTarget.files?.[0];
              event.currentTarget.value = "";
              if (!file) return;
              if (!file.size || file.size > 8 * 1024 * 1024 || !["image/jpeg", "image/png", "image/webp"].includes(file.type)) {
                toast.error("Elige una foto JPG, PNG o WEBP de máximo 8 MB.");
                return;
              }
              setCoverFile(file);
              setClearCover(false);
            }} />
          <p className="text-sm text-muted-foreground">Usa una foto panorámica, idealmente 3:1. El logo se toma del perfil de la empresa.</p>
          {coverFile && <p className="break-words text-sm font-medium">{coverFile.name}</p>}
          {!clearCover && (coverFile || query.data?.coverMediaRef) && <Button type="button" variant="ghost" size="sm" disabled={saving}
            onClick={() => { setCoverFile(null); setClearCover(Boolean(query.data?.coverMediaRef)); }}>
            <Trash2 className="mr-1.5 size-4" />Quitar portada
          </Button>}
        </div>
        <label className="mt-6 flex cursor-pointer items-center justify-between gap-4 rounded-2xl border bg-muted/30 p-4">
          <span><strong id="restaurant-menu-publish-label" className="block">Publicar el menú</strong><span id="restaurant-menu-publish-help" className="text-sm text-muted-foreground">Al activarlo, cualquier persona con el enlace o QR podrá verlo.</span></span>
          <Checkbox className="size-6" checked={published} disabled={saving}
            aria-labelledby="restaurant-menu-publish-label" aria-describedby="restaurant-menu-publish-help"
            onCheckedChange={checked => setPublished(checked === true)} />
        </label>
        <fieldset className="mt-6 rounded-2xl border p-4" disabled={!published || saving}>
          <legend className="px-2 font-semibold">Pedidos</legend>
          <div className="grid gap-3 sm:grid-cols-2">
            <label className="flex min-h-11 cursor-pointer items-center gap-3 rounded-xl border px-3 has-[:disabled]:cursor-not-allowed">
              <Checkbox checked={published && acceptPickup} disabled={!published || saving}
                onCheckedChange={checked => setAcceptPickup(checked === true)} />
              Recogida en el restaurante
            </label>
            <label className="flex min-h-11 cursor-pointer items-center gap-3 rounded-xl border px-3 has-[:disabled]:cursor-not-allowed">
              <Checkbox checked={published && acceptDelivery} disabled={!published || saving}
                onCheckedChange={checked => setAcceptDelivery(checked === true)} />
              Domicilio
            </label>
          </div>
          <p className="mt-3 text-sm text-muted-foreground">
            Los pedidos abren el WhatsApp de la sede. Puedes pausar la recepción desmarcando ambas opciones.
          </p>
        </fieldset>
        {sharedFromAnotherSite ? <p className="mt-6 rounded-xl border bg-muted/50 p-4 text-sm">Esta sede usa una carta compartida. Puedes editarla desde su sede principal.</p>
          : <fieldset className="mt-6 space-y-2 rounded-2xl border p-4" disabled={saving}>
            <legend className="px-2 font-semibold">Sedes que usan esta carta</legend>
            <label className="flex min-h-11 items-center gap-3 rounded-xl border bg-muted/30 px-3">
              <Checkbox checked disabled />
              <span>{business.data?.name}<span className="block text-sm text-muted-foreground">Sede principal</span></span>
            </label>
            {availableSites.isLoading && <p role="status" className="text-sm text-muted-foreground">Cargando sedes…</p>}
            {availableSites.isError && <p role="alert" className="text-sm text-muted-foreground">No se pudieron cargar las sedes. <Button type="button" variant="link" onClick={() => void availableSites.refetch()}>Reintentar</Button></p>}
            {otherRestaurantSites.map(site => <label key={site.businessId} className="flex min-h-11 cursor-pointer items-center gap-3 rounded-xl border px-3">
              <Checkbox checked={siteBusinessIds.includes(site.businessId)} disabled={saving}
                onCheckedChange={checked => setSiteBusinessIds(current => checked === true
                  ? [...current, site.businessId] : current.filter(id => id !== site.businessId))} />
              <span>{site.name}{site.address && <span className="block text-sm text-muted-foreground">{site.address}</span>}</span>
            </label>)}
          </fieldset>}
        <div className="mt-7 border-t pt-6"><div className="mb-4 flex flex-wrap items-center justify-between gap-2"><div><h2 className="text-xl font-semibold">Productos de la carta</h2><p className="mt-1 text-sm text-muted-foreground">Solo estos productos aparecerán en el menú público. Los ingredientes no se pueden publicar.</p></div><span className="rounded-full bg-primary/10 px-3 py-1 text-sm font-semibold text-primary">{selectedProducts.length} seleccionados</span></div>
          <ProductPicker businessId={businessId} selectedProductIds={new Set(selectedProducts.map((product) => product.productId))}
            excludeIngredients disabled={saving || selectedProducts.length >= 500}
            label="Buscar producto para el menú" inputId="digital-menu-product-search"
            onSelect={(product) => setSelectedProducts((current) => current.some((item) => item.productId === product.productId)
              ? current : [...current, { productId: product.productId,
                productName: product.productName, productCode: product.productCode,
                publicDescription: null }])}/>
          {!selectedProducts.length ? <p className="mt-5 rounded-2xl border border-dashed p-5 text-sm text-muted-foreground">Aún no has elegido productos. Busca uno arriba para construir la carta.</p>
            : <div className="mt-5 divide-y overflow-hidden rounded-2xl border">{selectedProducts.map((product, index) =>
              <div key={product.productId} className="grid gap-3 p-4 sm:grid-cols-[minmax(0,1fr)_auto] sm:items-start"><div className="min-w-0"><strong className="block truncate">{product.productName}</strong><p className="text-xs text-muted-foreground">{product.productCode || "Sin código"}</p><label className="mt-3 block text-sm text-muted-foreground">Descripción pública opcional<textarea className="mt-1 min-h-20 w-full resize-y rounded-xl border bg-background p-3 text-sm text-foreground outline-none focus-visible:ring-2 focus-visible:ring-primary" maxLength={400} value={product.publicDescription ?? ""} onChange={(event) => setSelectedProducts((current) => current.map((item) => item.productId === product.productId ? { ...item, publicDescription: event.target.value } : item))} placeholder="Describe este plato para tus clientes"/></label></div>
                <div className="flex flex-wrap gap-1">
                  <Button variant="outline" disabled={saving} aria-label={`Adicionales de ${product.productName}`}
                    onClick={() => setOptionsDraft({ productId: product.productId, groups: product.optionGroups ?? [], productNames: {} })}>
                    Adicionales{product.optionGroups?.length ? ` (${product.optionGroups.length})` : ""}
                  </Button>
                  <Button variant="outline" size="icon" aria-label={`Subir ${product.productName}`} disabled={index === 0 || saving} onClick={() => moveProduct(index, -1)}><ArrowUp className="h-4 w-4"/></Button>
                  <Button variant="outline" size="icon" aria-label={`Bajar ${product.productName}`} disabled={index === selectedProducts.length - 1 || saving} onClick={() => moveProduct(index, 1)}><ArrowDown className="h-4 w-4"/></Button>
                  <Button variant="outline" size="icon" aria-label={`Quitar ${product.productName} del menú`} disabled={saving} onClick={() => removeProduct(product.productId)}><Trash2 className="h-4 w-4"/></Button>
                </div></div>)}</div>}
        </div>
        <div className="mt-6 flex flex-wrap gap-2"><Button className="min-h-12 px-6" disabled={!title.trim() || saving || sharedFromAnotherSite} onClick={() => void save()}><Save className="mr-2 h-4 w-4"/>{saving ? "Guardando…" : "Guardar menú"}</Button>
          <Button variant="outline" className="min-h-12 px-5" onClick={() => setPreviewOpen(true)}><Eye className="mr-2 h-4 w-4"/>Vista previa</Button></div>
      </section>
      <aside className="rounded-[2rem] border bg-card p-5 text-center shadow-sm sm:p-7">
        <span className="mx-auto grid h-14 w-14 place-items-center rounded-2xl bg-primary/10 text-primary"><QrCode className="h-7 w-7"/></span>
        <h2 className="mt-4 text-xl font-semibold">Enlaces y QR</h2>
        {menuLink ? <><div className="mx-auto mt-5 grid aspect-square w-full max-w-[246px] place-items-center rounded-3xl border bg-white p-4">{query.data?.isPublished
          // The SVG is generated by the existing server-side QR renderer.
          // eslint-disable-next-line @next/next/no-img-element
          ? <img src={`/api/public/v1/restaurant-menus/${query.data.publicCode}/qr?url=${encodeURIComponent(menuLink)}`} alt="QR del menú de consulta" width={212} height={212} className="h-auto w-full object-contain"/>
          : <QrCode className="h-20 w-20 text-slate-300"/>}</div>
          {query.data?.isPublished && <>
            <p className="mt-4 text-sm text-muted-foreground">El QR abre el menú de esta sede en modo consulta.</p>
            <div className="mt-5 flex flex-wrap justify-center gap-2">
              <Button variant="outline" onClick={() => void copyLink("menu", menuLink)}>{copied === "menu" ? <Check aria-hidden /> : <Copy aria-hidden />}Copiar enlace del menú</Button>
              <Button asChild variant="ghost"><a href={menuLink} target="_blank" rel="noreferrer"><ArrowUpRight aria-hidden />Ver menú</a></Button>
              <Button variant="outline" onClick={() => void copyLink("orders", ordersLink)}>{copied === "orders" ? <Check aria-hidden /> : <Copy aria-hidden />}Copiar enlace de pedidos</Button>
              <Button asChild variant="ghost"><a href={ordersLink} target="_blank" rel="noreferrer"><ArrowUpRight aria-hidden />Ver pedidos</a></Button>
            </div>
          </>}
          {!query.data?.isPublished && <p className="mt-4 text-xs text-amber-700 dark:text-amber-300">El QR estará disponible al publicar el menú.</p>}</>
          : <p className="mt-6 text-sm text-muted-foreground">Guarda el menú para crear su enlace y QR permanentes.</p>}
      </aside>
    </div>}
    <Dialog open={!!editingOptions} onOpenChange={open => !open && setOptionsDraft(null)}>
      {editingOptions && optionsDraft && businessId && <DialogContent className="max-h-[90dvh] max-w-xl overflow-y-auto rounded-2xl" aria-describedby={undefined}>
        <DialogHeader><DialogTitle>Adicionales de {editingOptions.productName}</DialogTitle></DialogHeader>
        <p className="text-sm text-muted-foreground">Busca adicionales en el catálogo. Los grupos vacíos se descartan al aplicar.</p>
        {optionsDraft.groups.map((group, index) => {
          const update = (changes: Partial<RestaurantMenuOptionGroup>) => setOptionGroups(groups => groups.map(value => (
            value.groupId === group.groupId ? { ...value, ...changes } : value)));
          return <fieldset key={group.groupId} className="space-y-3 rounded-xl border p-3">
            <legend className="px-1 font-semibold">{group.name.trim() || `Grupo ${index + 1}`}</legend>
            <div className="grid gap-3 sm:grid-cols-[minmax(0,1fr)_5rem_5rem]">
              <label className="text-sm">Nombre<Input value={group.name} maxLength={80} onChange={event => update({ name: event.target.value })} /></label>
              <label className="text-sm">Mínimo<Input type="number" min={0} max={20} value={group.minimum} onChange={event => update({ minimum: Number(event.target.value) })} /></label>
              <label className="text-sm">Máximo<Input type="number" min={1} max={20} value={group.maximum} onChange={event => update({ maximum: Number(event.target.value) })} /></label>
            </div>
            <ProductPicker businessId={businessId} excludeIngredients disabled={group.productIds.length >= 20}
              selectedProductIds={new Set(group.productIds)} excludedProductIds={new Set([editingOptions.productId, ...group.productIds])}
              inputId={`digital-menu-option-${group.groupId}`} label="Buscar adicional"
              onSelect={product => setOptionsDraft(current => current ? {
                ...current,
                groups: current.groups.map(value => value.groupId === group.groupId && !value.productIds.includes(product.productId)
                  ? { ...value, productIds: [...value.productIds, product.productId] } : value),
                productNames: { ...current.productNames, [product.productId]: product.productName },
              } : null)}/>
            {group.productIds.length > 0 && <ul className="divide-y rounded-lg border px-3">{group.productIds.map(productId => {
              const name = optionsDraft.productNames[productId] ?? selectedOptionNames[productId] ??
                configuredOptionNames.get(productId) ?? "Producto del catálogo";
              return <li key={productId} className="flex min-h-11 items-center justify-between gap-3 text-sm">
                <span>{name}</span>
                <Button variant="ghost" size="icon" aria-label={`Quitar ${name}`} onClick={() => update({
                  productIds: group.productIds.filter(id => id !== productId),
                })}><Trash2 className="size-4" /></Button>
              </li>;
            })}</ul>}
            <Button variant="ghost" onClick={() => setOptionGroups(current => current.filter(value => value.groupId !== group.groupId))}>Quitar grupo</Button>
          </fieldset>;
        })}
        <div className="flex flex-wrap justify-between gap-2">
          <Button variant="outline" disabled={optionsDraft.groups.length >= 5}
            onClick={() => setOptionGroups(groups => [...groups, { groupId: crypto.randomUUID(), name: "", minimum: 0, maximum: 1, productIds: [] }])}>Añadir grupo</Button>
          <div className="flex gap-2"><Button variant="ghost" onClick={() => setOptionsDraft(null)}>Cancelar</Button>
            <Button onClick={applyOptions}>Aplicar</Button></div>
        </div>
      </DialogContent>}
    </Dialog>
    <Dialog open={previewOpen} onOpenChange={setPreviewOpen}>
      <DialogContent className="flex h-[min(92vh,1000px)] w-[min(96vw,1120px)] max-w-none flex-col gap-0 overflow-hidden rounded-3xl p-0" aria-label="Vista previa del menú digital">
        <DialogHeader className="flex-row items-center justify-between gap-3 border-b px-6 py-4 pr-12 text-left"><div><DialogTitle>Vista previa del menú</DialogTitle><p className="mt-1 text-xs text-muted-foreground">Así lo verá el cliente. Guarda la selección de productos para verla aquí; la vista previa no publica la carta.</p></div>
          <div className="flex gap-1 rounded-xl border bg-muted/40 p-1"><Button size="sm" variant={previewMode === "phone" ? "default" : "ghost"} onClick={() => setPreviewMode("phone")} aria-label="Vista de celular"><Smartphone className="mr-1.5 h-4 w-4"/>Celular</Button><Button size="sm" variant={previewMode === "desktop" ? "default" : "ghost"} onClick={() => setPreviewMode("desktop")} aria-label="Vista de computador"><Monitor className="mr-1.5 h-4 w-4"/>Computador</Button></div></DialogHeader>
        <div className="min-h-0 flex-1 overflow-auto bg-stone-200/70 p-3 dark:bg-slate-950 sm:p-6"><div className={`mx-auto overflow-hidden bg-background shadow-2xl transition-[max-width,border-radius] duration-300 ${previewMode === "phone" ? "max-w-[390px] rounded-[2rem] border-[8px] border-slate-800" : "max-w-[960px] rounded-2xl border"}`}>
          {previewOpen && <PublicRestaurantMenu key={businessId} preview previewBusinessId={businessId ?? undefined} previewPhone={previewMode === "phone"} previewTitle={title} previewIntroduction={introduction}
            previewCoverUrl={clearCover ? null : coverPreview ?? undefined} />}</div></div>
      </DialogContent>
    </Dialog>
  </div>;
}
