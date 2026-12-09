"use client";

import { useEffect, useMemo, useRef, useState } from "react";
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import Image from "next/image";
import Link from "next/link";
import { ArrowUpRight, ChefHat, ChevronDown, ChevronRight, MapPin, Minus, Plus, Search, ShoppingBag } from "lucide-react";
import { restaurantDigitalMenuApi, type RestaurantDigitalMenuProduct, type RestaurantDigitalMenuProductPage, type RestaurantDigitalMenuView, type PublicRestaurantOptionSelection } from
  "@/services/api/restaurant-digital-menu";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { formatCurrency } from "@/lib/utils";
import { compactRestaurantMenuCode } from "@/lib/restaurant-links";
import { PublicRestaurantOrderCart, type RestaurantCartLine } from "./public-restaurant-order-cart";
import loadingStyles from "./public-restaurant-menu-loading.module.css";

const formatQuantity = new Intl.NumberFormat("es-CO", { maximumFractionDigits: 3 });

function safeImageUrl(value: string | null): string | null {
  if (!value) return null;
  if (value.startsWith("/")) return value;
  try {
    const parsed = new URL(value);
    return parsed.protocol === "https:" || parsed.protocol === "http:"
      ? value : null;
  } catch { return null; }
}

export function PublicRestaurantMenu({ code, access = "menu", preview = false, previewBusinessId, previewTitle,
  previewIntroduction, previewCoverUrl, previewPhone = false }: { code?: string;
  access?: "menu" | "orders" | "choose-order-site";
  preview?: boolean; previewBusinessId?: string; previewTitle?: string; previewIntroduction?: string;
  previewPhone?: boolean; previewCoverUrl?: string | null }) {
  const [siteChosen, setSiteChosen] = useState(false);
  const [activeCategoryId, setActiveCategoryId] = useState<string | null>(null);
  const [search, setSearch] = useState("");
  const [searchTerm, setSearchTerm] = useState("");
  const [cart, setCart] = useState<RestaurantCartLine[]>([]);
  const [cartOpen, setCartOpen] = useState(false);
  const [detail, setDetail] = useState<{ product: RestaurantDigitalMenuProduct; lineId?: string;
    options: PublicRestaurantOptionSelection[] } | null>(null);
  const detailTrigger = useRef<HTMLButtonElement>(null);
  const menuHeading = useRef<HTMLHeadingElement>(null);
  const nextPageButton = useRef<HTMLButtonElement>(null);
  const cartQuantity = cart.reduce((sum, item) => sum + item.quantity, 0);
  const chooseSite = access === "choose-order-site";
  const menuQuery = useQuery({
    queryKey: ["restaurant-menu-header", preview, preview ? previewBusinessId : code, chooseSite],
    queryFn: async (): Promise<RestaurantDigitalMenuView> => {
      if (preview) return restaurantDigitalMenuApi.preview();
      const response = await fetch(`/api/public/v1/restaurant-menus/${encodeURIComponent(code ?? "")}${chooseSite ? "?includeSites=true" : ""}`,
        { cache: "no-store" });
      if (!response.ok) throw new Error("Este menú no está disponible.");
      return response.json();
    },
    gcTime: 0,
    retry: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const menu = menuQuery.data;
  const error = menuQuery.error && (preview && (menuQuery.error as { statusCode?: number }).statusCode === 404
    ? "El menú no está disponible para la sede seleccionada. Elige una sede Restaurante y Bar."
    : menuQuery.error.message || "No pudimos abrir el menú.");
  const sites = menu?.sites ?? [];
  const selectingSite = chooseSite && sites.length > 1 && !siteChosen;
  const ordering = Boolean(!preview && access !== "menu" && code && (menu?.acceptPickupOrders || menu?.acceptDeliveryOrders));
  const cartFull = cart.length >= 40 || cartQuantity >= 200;

  function openDetail(product: RestaurantDigitalMenuProduct, trigger: HTMLButtonElement, line?: RestaurantCartLine) {
    detailTrigger.current = trigger;
    setDetail({ product, lineId: line?.id, options: line?.options ?? [] });
  }

  function changeOptionQuantity(groupId: string, productId: string, quantity: number) {
    setDetail(current => {
      if (!current) return current;
      const options = current.options.filter(choice => choice.groupId !== groupId || choice.productId !== productId);
      if (quantity > 0) options.push({ groupId, productId, quantity: quantity === 1 ? undefined : quantity });
      return { ...current, options };
    });
  }

  function confirmDetail() {
    if (!detail) return;
    const selections = detail.options.length ? detail.options : undefined;
    if (detail.lineId) {
      setCart(current => {
        const existing = current.find(line => line.id === detail.lineId);
        const prior = existing?.options ?? [];
        if (!existing || (prior.length === detail.options.length && prior.every(choice =>
          detail.options.some(option => option.groupId === choice.groupId && option.productId === choice.productId &&
            (option.quantity ?? 1) === (choice.quantity ?? 1))))) return current;
        return current.map(line => line.id === detail.lineId ? { ...line, options: selections } : line);
      });
    } else {
      addToCart(detail.product, selections);
    }
    setDetail(null);
  }

  function addToCart(product: RestaurantDigitalMenuProduct, selections?: PublicRestaurantOptionSelection[]) {
    setCart(current => {
      const existing = !selections && current.find(item => item.product.productId === product.productId && !item.note && !item.options && item.quantity < 50);
      return existing
        ? current.map(item => item.id === existing.id ? { ...item, quantity: Number((item.quantity + 1).toFixed(3)) } : item)
        : [...current, { id: crypto.randomUUID(), product, quantity: 1, note: "", options: selections }];
    });
  }

  useEffect(() => {
    const timeout = window.setTimeout(() => setSearchTerm(search.trim()), 250);
    return () => window.clearTimeout(timeout);
  }, [search]);

  const catalog = useInfiniteQuery({
    queryKey: ["restaurant-menu-products", preview, preview ? previewBusinessId : code, activeCategoryId, searchTerm],
    queryFn: async ({ pageParam, signal }): Promise<RestaurantDigitalMenuProductPage> => {
      if (preview) return restaurantDigitalMenuApi.previewProducts(activeCategoryId, searchTerm, pageParam, signal);
      const params = new URLSearchParams({ page: String(pageParam) });
      if (activeCategoryId) params.set("categoryId", activeCategoryId);
      if (searchTerm) params.set("search", searchTerm);
      const response = await fetch(`/api/public/v1/restaurant-menus/${encodeURIComponent(code ?? "")}/products?${params}`,
        { signal, cache: "no-store" });
      if (!response.ok) throw new Error("No pudimos cargar los productos.");
      return response.json();
    },
    initialPageParam: 1,
    getNextPageParam: (lastPage, _pages, lastPageParam) => lastPage.hasMore ? lastPageParam + 1 : undefined,
    enabled: Boolean(menu?.categories.length && !selectingSite),
    gcTime: 0,
    retry: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const { fetchNextPage, hasNextPage, isFetching, isFetchNextPageError } = catalog;
  const products = useMemo(() => catalog.data?.pages.flatMap(page => page.items) ?? [], [catalog.data]);

  useEffect(() => {
    const button = nextPageButton.current;
    if (!button || activeCategoryId || selectingSite || !hasNextPage || isFetching || isFetchNextPageError ||
        search.trim() !== searchTerm || typeof IntersectionObserver === "undefined") return;
    const observer = new IntersectionObserver(([entry]) => {
      if (entry.isIntersecting) {
        observer.disconnect();
        void fetchNextPage({ cancelRefetch: false });
      }
    }, { rootMargin: "0px 0px 140px" });
    observer.observe(button);
    return () => observer.disconnect();
  }, [activeCategoryId, fetchNextPage, hasNextPage, isFetching, isFetchNextPageError, search, searchTerm, selectingSite]);
  const cover = preview && previewCoverUrl !== undefined ? previewCoverUrl : safeImageUrl(menu?.coverUrl ?? null);
  const logo = safeImageUrl(menu?.logoUrl ?? null);
  const description = preview ? previewIntroduction : menu?.introduction;
  const detailImage = safeImageUrl(detail?.product.imageUrl ?? null);
  const canEditOptions = Boolean(detail && ordering && (detail.lineId || detail.product.canOrder));
  if (menuQuery.isPending) return <main className={`${loadingStyles.stage} ${preview ? "min-h-[55dvh]" : "min-h-dvh"}`}>
    <div role="status">
      <span className="sr-only">Cargando</span>
      <div className={loadingStyles.book} aria-hidden="true">
        <span className={loadingStyles.lines} />
        <span className={loadingStyles.leaf} />
      </div>
    </div>
  </main>;
  const sitePicker = selectingSite && <Dialog open>
    <DialogContent showClose={false} overlayClassName="bg-white/45 backdrop-blur-[5px] motion-reduce:animate-none"
      className="flex max-h-[min(85dvh,38rem)] w-[calc(100%-1.5rem)] max-w-md flex-col gap-0 overflow-hidden rounded-[1.65rem] border-[#dce6dd] bg-white p-0 font-sans text-[#18221e] shadow-[0_24px_72px_-24px_#183d2e70] motion-reduce:animate-none"
      onEscapeKeyDown={event => event.preventDefault()} onInteractOutside={event => event.preventDefault()}
      onCloseAutoFocus={event => {
        event.preventDefault();
        menuHeading.current?.focus({ preventScroll: true });
      }}>
        <DialogHeader className="shrink-0 px-5 pb-4 pt-6 text-left sm:px-7 sm:pt-7">
          <DialogTitle className="text-2xl font-semibold tracking-tight sm:text-3xl">Elige una sede</DialogTitle>
          <DialogDescription className="mt-2 text-sm leading-relaxed text-[#53645a]">Verás la carta y los precios de esa ubicación.</DialogDescription>
        </DialogHeader>
        <ul className="grid min-h-0 gap-2.5 overflow-y-auto overscroll-contain px-5 pb-6 pt-1 sm:px-7 sm:pb-7" aria-label="Sedes con carta publicada">
          {sites.map(site => {
            const content = <>
              <span className="grid size-10 shrink-0 place-items-center rounded-xl bg-[#e8f1eb] text-[#235c47]" aria-hidden="true"><MapPin size={18} /></span>
              <span className="min-w-0 flex-1">
                <span className="block break-words text-[1.0625rem] font-semibold leading-snug">{site.name}</span>
                {site.address && <span className="mt-1 block break-words text-sm leading-relaxed text-[#53645a]">{site.address}</span>}
              </span>
              <span className="grid size-8 shrink-0 place-items-center rounded-full text-[#315e4d] transition-colors group-hover:bg-[#e8f1eb]" aria-hidden="true"><ChevronRight size={18} /></span>
            </>;
            const rowClass = "group flex min-h-[4.75rem] w-full items-center gap-3 rounded-2xl border border-[#dce6dd] bg-white px-3 py-3.5 text-left transition-colors hover:border-[#698b77] hover:bg-[#f7faf7] focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[#245b48] sm:px-4";
            const compactCode = compactRestaurantMenuCode(site.publicCode);
            if (!compactCode) return null;
            return <li key={site.publicCode}>{site.publicCode === code
              ? <button type="button" className={rowClass} onClick={() => setSiteChosen(true)}>{content}</button>
              : <Link prefetch={false} className={rowClass} href={`/p/${compactCode}?s=1`}>{content}</Link>}</li>;
          })}
        </ul>
    </DialogContent>
  </Dialog>;
  return <main className="min-h-dvh bg-background font-sans text-foreground">
    <div className={`mx-auto max-w-5xl px-4 ${previewPhone ? "" : "sm:px-8"} ${cart.length ? "pb-[calc(4.5rem+env(safe-area-inset-bottom))]" : "pb-[env(safe-area-inset-bottom)]"}`}>
      <header className={`-mx-4 border-b border-border ${previewPhone ? "" : "sm:-mx-8"}`}>
        {cover && <div className="bg-muted">
          {/* eslint-disable-next-line @next/next/no-img-element -- La portada usa la imagen administrada de la sede. */}
          <img src={cover} alt="Portada del restaurante" className="aspect-[3/1] max-h-60 w-full object-cover" />
        </div>}
        <div className={`relative flex items-start gap-3 px-4 py-5 ${previewPhone ? "" : "sm:px-8"}`}>
          {logo && <div className={`grid size-14 shrink-0 place-items-center overflow-hidden rounded-xl border bg-card p-1.5 ${cover ? "-mt-8 shadow-sm ring-2 ring-background" : ""}`}>
            {/* eslint-disable-next-line @next/next/no-img-element -- El logo proviene del perfil de la empresa. */}
            <img src={logo} alt="Logo de la empresa" className="h-full w-full object-contain" />
          </div>}
          <div className="min-w-0">
            <h1 ref={menuHeading} tabIndex={-1} className="break-words text-2xl font-semibold tracking-tight focus:outline-none sm:text-3xl">{(preview && previewTitle?.trim()) || menu?.title || "Menú no disponible"}</h1>
            {description && <p className="mt-1 max-w-prose text-sm leading-relaxed text-muted-foreground">{description}</p>}
          </div>
        </div>
      </header>
      {error && <div role="alert" className="mt-6 rounded-2xl border border-rose-300 bg-rose-50 p-4 text-rose-900 dark:bg-rose-950 dark:text-rose-100">{error}</div>}
      {menu && !menu.categories.length && <div className="mt-5 rounded-xl border bg-card px-4 py-8 text-center"><ChefHat className="mx-auto size-7 text-primary"/><h2 className="mt-3 text-lg font-semibold">{preview ? "Elige los productos de tu carta" : "Pronto encontrarás nuestra carta aquí"}</h2>{preview && <p className="mt-2 text-sm text-muted-foreground">Guarda una selección de productos para verla aquí.</p>}</div>}
      {menu && menu.categories.length > 0 && <><div className={`sticky top-0 z-10 -mx-4 border-b bg-background/95 px-4 py-2.5 backdrop-blur ${previewPhone ? "" : "sm:-mx-8 sm:px-8"}`}>
          <div role="group" aria-label="Categorías" className="flex gap-2 overflow-x-auto pb-1">{[{ categoryId: null, name: "Todos" }, ...menu.categories].map((category) =>
            <button key={category.categoryId ?? "all"} type="button" onClick={() => {
              if (activeCategoryId === category.categoryId) return;
              setActiveCategoryId(category.categoryId);
              setSearch("");
              setSearchTerm("");
            }} aria-pressed={activeCategoryId === category.categoryId} className={`min-h-10 shrink-0 rounded-full border px-3.5 text-sm font-semibold transition ${activeCategoryId === category.categoryId ? "border-primary bg-primary text-primary-foreground" : "bg-card hover:border-primary/50"}`}>{category.name}</button>)}</div>
        </div>
        <label className="relative mt-3 block w-full"><Search className="absolute left-3 top-3 size-4 text-muted-foreground" aria-hidden/>
          <input value={search} maxLength={120} onChange={event => setSearch(event.target.value)}
            aria-label={activeCategoryId ? "Buscar en esta categoría" : "Buscar en la carta"}
            placeholder={activeCategoryId ? "Buscar en esta categoría" : "Buscar en la carta"}
            className="h-10 w-full rounded-lg border bg-card pl-9 pr-3 text-base outline-none focus:border-primary"/>
        </label>
          {(selectingSite || catalog.isPending) && <div aria-hidden="true" className={`mt-3 grid gap-2 ${previewPhone ? "" : "md:grid-cols-2"}`}>
            {Array.from({ length: 4 }, (_, index) => <div key={index} className={`h-24 rounded-xl bg-muted ${selectingSite ? "" : "motion-safe:animate-pulse"}`} />)}
          </div>}
          <div className={`mt-3 grid gap-2.5 ${previewPhone ? "" : "md:grid-cols-2"}`}>{products.map((product) => {
            const image = safeImageUrl(product.imageUrl);
            return <article key={product.productId} className="relative flex items-start gap-3 rounded-xl border bg-card p-2.5 transition-colors hover:border-primary/40 sm:p-3">
              <button type="button" aria-label={`Ver ${product.name}`} aria-haspopup="dialog"
                className="absolute inset-0 rounded-xl focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary"
                onClick={event => openDetail(product, event.currentTarget)} />
              <div className="grid size-16 shrink-0 place-items-center overflow-hidden rounded-lg bg-muted sm:size-20">{image
                // Product image URLs may come from tenant media storage.
                // eslint-disable-next-line @next/next/no-img-element
                ? <img src={image} alt="" loading="lazy" className="h-full w-full object-cover"/>
                : <ChefHat aria-hidden className="size-6 text-primary/55"/>}</div>
              <div className="min-w-0 flex-1"><h3 className="break-words text-sm font-semibold leading-snug sm:text-base">{product.name}</h3>
                {product.description && <p className="mt-1 text-xs leading-snug text-muted-foreground sm:text-sm">{product.description}</p>}
                <div className="mt-1.5 flex min-h-9 items-center justify-between gap-1"><span className="shrink-0 text-sm font-semibold tabular-nums text-primary">{formatCurrency(product.price, product.currencyCode, 2)}</span>
                {ordering && product.canOrder && <Button type="button" variant="outline" size="sm" aria-label={`Agregar ${product.name} al pedido`}
                  className="relative min-h-9 shrink-0 gap-1 rounded-lg px-2 text-primary hover:text-primary sm:px-3"
                  disabled={cartFull}
                  onClick={event => {
                    if (!product.optionGroups?.length) return addToCart(product);
                    openDetail(product, event.currentTarget);
                  }}><Plus className="h-4 w-4" />Agregar</Button>}</div>
              </div></article>;
          })}</div>
          {catalog.isError && !isFetchNextPageError && <div role="alert" className="mt-6 rounded-xl border p-4 text-center">
            No pudimos cargar los productos. <Button variant="link" onClick={() => void catalog.refetch()}>Reintentar</Button>
          </div>}
          {catalog.isSuccess && !products.length && <div className="mt-8 rounded-[1.75rem] border border-dashed p-12 text-center text-slate-500">
            {activeCategoryId ? "No encontramos productos en esta categoría." : "No encontramos productos en la carta."}
          </div>}
          {hasNextPage && <button ref={nextPageButton} type="button" className="mx-auto mt-8 flex min-h-12 items-center gap-2 rounded-full border bg-white px-6 font-semibold transition hover:border-emerald-600 dark:bg-slate-900"
            disabled={isFetching || search.trim() !== searchTerm} onClick={() => void fetchNextPage({ cancelRefetch: false })}>
            {catalog.isFetchingNextPage ? "Cargando…" : isFetchNextPageError ? "Reintentar carga" : "Ver más productos"}<ChevronDown className="h-4 w-4" aria-hidden />
          </button>}
      </>}
      {sitePicker}
      {ordering && code && menu && <>
        {cart.length > 0 && <button type="button" onClick={() => setCartOpen(true)}
          className="fixed inset-x-4 bottom-[max(0.75rem,env(safe-area-inset-bottom))] z-20 mx-auto flex min-h-12 max-w-sm items-center justify-between gap-4 rounded-xl bg-primary px-5 text-sm font-semibold text-primary-foreground shadow-lg focus-visible:ring-2 focus-visible:ring-primary">
          <span className="flex items-center gap-2"><ShoppingBag className="h-5 w-5" /> Ver pedido</span>
          <span aria-live="polite">{formatQuantity.format(cartQuantity)} {cartQuantity === 1 ? "unidad" : "unidades"}</span>
        </button>}
        <PublicRestaurantOrderCart code={code} open={cartOpen} onOpenChange={setCartOpen}
          lines={cart} onLinesChange={setCart} pickup={!!menu.acceptPickupOrders} delivery={!!menu.acceptDeliveryOrders}
          onEditOptions={(line, trigger) => openDetail(line.product, trigger, line)} />
      </>}
      <Dialog open={!!detail} onOpenChange={open => !open && setDetail(null)}>
        {detail && <DialogContent className="z-[1003] flex max-h-[min(90dvh,780px)] w-[calc(100%-1rem)] flex-col gap-0 overflow-hidden rounded-2xl bg-card p-0"
          overlayClassName="z-[1002] bg-slate-950/60" onCloseAutoFocus={event => {
            event.preventDefault();
            detailTrigger.current?.focus({ preventScroll: true });
          }}>
          <DialogHeader className="shrink-0 border-b px-4 py-4 pr-12 text-left sm:px-6">
            <DialogTitle className="text-xl">{detail.product.name}</DialogTitle>
            <DialogDescription className="sr-only">{detail.lineId ? "Edita los adicionales de esta porción." : "Detalle del producto"}</DialogDescription>
          </DialogHeader>
          <div className="min-h-0 overflow-y-auto overscroll-contain">
            {detailImage && <div className="bg-muted">
              {/* eslint-disable-next-line @next/next/no-img-element -- Reutiliza la imagen administrada del catálogo. */}
              <img src={detailImage} alt={`Foto de ${detail.product.name}`} className="block h-[clamp(9rem,32dvh,18rem)] w-full object-cover" />
            </div>}
            <div className="space-y-4 p-4 sm:px-6">
            {detail.product.description && <p className="whitespace-pre-line text-sm leading-relaxed text-muted-foreground">{detail.product.description}</p>}
            <p className="text-lg font-semibold tabular-nums text-primary">{formatCurrency(detail.product.price, detail.product.currencyCode, 2)}</p>
            {canEditOptions && !!detail.product.optionGroups?.length && <p className="text-sm font-medium">Cantidades por plato</p>}
            {canEditOptions && detail.product.optionGroups?.map(group => {
              const picked = detail.options.filter(option => option.groupId === group.groupId);
              const kinds = group.maximum === 1 ? "tipo" : "tipos";
              return <fieldset key={group.groupId} className="space-y-1 rounded-xl border px-3 pb-2">
                <legend className="px-1 font-semibold">{group.name}</legend>
                <p className="mb-2 text-sm text-muted-foreground">{group.minimum === 0 ? `Opcional · Hasta ${group.maximum} ${kinds}` : group.minimum === group.maximum
                  ? `Elige ${group.minimum} ${kinds}` : `Elige de ${group.minimum} a ${group.maximum} ${kinds}`}</p>
                {group.options.length < group.minimum && <p role="status" className="text-sm text-amber-700">Opciones obligatorias agotadas.</p>}
                {group.options.map(option => {
                  const selected = picked.find(choice => choice.productId === option.productId);
                  const quantity = selected ? (selected.quantity ?? 1) : 0;
                  return <div key={option.productId} className="flex min-h-11 items-center justify-between gap-3 rounded-lg bg-muted/50 py-1 pl-2.5 pr-1.5 text-sm">
                    <div className="min-w-0">
                      <p className="break-words font-medium">{option.name}</p>
                      {option.referencePrice != null && option.currencyCode && <p className="mt-0.5 text-xs tabular-nums text-muted-foreground">
                        {formatCurrency(option.referencePrice, option.currencyCode, 2)} por unidad
                      </p>}
                    </div>
                    <div className="flex shrink-0 items-center rounded-md border bg-card" role="group" aria-label={`Cantidad de ${option.name} por plato`}>
                      <Button type="button" variant="ghost" size="icon" className="size-9 rounded-r-none" aria-label={`Quitar una unidad de ${option.name}`}
                        disabled={quantity === 0} onClick={() => changeOptionQuantity(group.groupId, option.productId, quantity - 1)}><Minus size={15} aria-hidden /></Button>
                      <output className="min-w-7 text-center tabular-nums">{quantity}</output>
                      <Button type="button" variant="ghost" size="icon" className="size-9 rounded-l-none" aria-label={`Agregar una unidad de ${option.name}`}
                        disabled={quantity >= 50 || (!selected && picked.length >= group.maximum)}
                        onClick={() => changeOptionQuantity(group.groupId, option.productId, quantity + 1)}><Plus size={15} aria-hidden /></Button>
                    </div>
                  </div>;
                })}
              </fieldset>;
            })}
            </div>
          </div>
          {canEditOptions && <div className="shrink-0 border-t px-4 pt-3 pb-[max(0.75rem,env(safe-area-inset-bottom))] sm:px-6">
            <Button type="button" className="min-h-11 w-full" disabled={(!detail.lineId && cartFull) || detail.product.optionGroups?.some(group =>
              detail.options.filter(choice => choice.groupId === group.groupId).length < group.minimum)} onClick={confirmDetail}>
              {detail.lineId ? "Guardar adicionales" : "Agregar al pedido"}
            </Button>
          </div>}
        </DialogContent>}
      </Dialog>
      <footer className="mt-5 flex justify-center border-t bg-background py-3 text-sm text-muted-foreground">
        <a href="https://www.auralyapp.co/" target="_blank" rel="noopener noreferrer"
          className="inline-flex min-h-11 items-center gap-2.5 rounded-xl px-3 transition hover:bg-emerald-100/60 focus-visible:ring-2 focus-visible:ring-emerald-600 dark:hover:bg-emerald-950">
          <Image src="/brand/auraly-mark.png" width={27} height={27} alt="" className="rounded-md" />
          <span>Hecho por <strong className="font-semibold text-[#173d36] dark:text-emerald-200">Auraly</strong></span>
          <ArrowUpRight className="h-4 w-4 text-emerald-800 dark:text-emerald-200" aria-hidden="true" />
        </a>
      </footer>
    </div>
  </main>;
}
