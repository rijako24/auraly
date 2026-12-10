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
import styles from "./public-restaurant-menu.module.css";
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
  const quantitiesByProduct = useMemo(() => {
    const quantities = new Map<string, number>();
    for (const { product, quantity } of cart) {
      quantities.set(product.productId, (quantities.get(product.productId) ?? 0) + quantity);
    }
    return quantities;
  }, [cart]);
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
      className={`${styles.theme} flex max-h-[min(85dvh,38rem)] w-[calc(100%-1.5rem)] max-w-md flex-col gap-0 overflow-hidden rounded-[1.65rem] border-border bg-white p-0 font-sans text-foreground shadow-xl motion-reduce:animate-none`}
      onEscapeKeyDown={event => event.preventDefault()} onInteractOutside={event => event.preventDefault()}
      onCloseAutoFocus={event => {
        event.preventDefault();
        menuHeading.current?.focus({ preventScroll: true });
      }}>
        <DialogHeader className="shrink-0 px-5 pb-4 pt-6 text-left sm:px-7 sm:pt-7">
          <DialogTitle className="text-2xl font-semibold tracking-tight sm:text-3xl">Elige una sede</DialogTitle>
          <DialogDescription className="mt-2 text-sm leading-relaxed text-muted-foreground">Verás la carta y los precios de esa ubicación.</DialogDescription>
        </DialogHeader>
        <ul className="grid min-h-0 gap-2.5 overflow-y-auto overscroll-contain px-5 pb-6 pt-1 sm:px-7 sm:pb-7" aria-label="Sedes con carta publicada">
          {sites.map(site => {
            const content = <>
              <span className="grid size-10 shrink-0 place-items-center rounded-xl bg-muted text-primary" aria-hidden="true"><MapPin size={18} /></span>
              <span className="min-w-0 flex-1">
                <span className="block break-words text-[1.0625rem] font-semibold leading-snug">{site.name}</span>
                {site.address && <span className="mt-1 block break-words text-sm leading-relaxed text-muted-foreground">{site.address}</span>}
              </span>
              <span className="grid size-8 shrink-0 place-items-center rounded-full text-primary transition-colors group-hover:bg-muted" aria-hidden="true"><ChevronRight size={18} /></span>
            </>;
            const rowClass = "group flex min-h-[4.75rem] w-full items-center gap-3 rounded-2xl border border-border bg-white px-3 py-3.5 text-left transition-colors hover:border-primary/50 hover:bg-muted focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary sm:px-4";
            const compactCode = compactRestaurantMenuCode(site.publicCode);
            if (!compactCode) return null;
            return <li key={site.publicCode}>{site.publicCode === code
              ? <button type="button" className={rowClass} onClick={() => setSiteChosen(true)}>{content}</button>
              : <Link prefetch={false} className={rowClass} href={`/p/${compactCode}?s=1`}>{content}</Link>}</li>;
          })}
        </ul>
    </DialogContent>
  </Dialog>;
  return <main className={`${styles.theme} ${styles.page}`}>
    <div className={`${styles.shell} ${cart.length ? "pb-[calc(5rem+env(safe-area-inset-bottom))]" : "pb-[env(safe-area-inset-bottom)]"}`}>
      <header className={styles.hero} data-cover={Boolean(cover)}>
        {cover && <>
          {/* eslint-disable-next-line @next/next/no-img-element -- Portada configurada por el restaurante. */}
          <img src={cover} alt="Portada del restaurante" className={styles.cover} />
        </>}
        <div className={styles.identity}>
          {logo && <div className={styles.logo}>
            {/* eslint-disable-next-line @next/next/no-img-element -- Logo configurado por la empresa. */}
            <img src={logo} alt="Logo de la empresa" className="h-full w-full object-contain" />
          </div>}
          <h1 ref={menuHeading} tabIndex={-1} className={styles.title}>{(preview && previewTitle?.trim()) || menu?.title || "Menú no disponible"}</h1>
          {description && <p className={styles.intro}>{description}</p>}
        </div>
      </header>
      {error && <div role="alert" className="mt-6 rounded-2xl border border-rose-300 bg-rose-50 p-4 text-rose-900 dark:bg-rose-950 dark:text-rose-100">{error}</div>}
      {menu && !menu.categories.length && <div className="mt-5 rounded-xl border bg-card px-4 py-8 text-center"><ChefHat className="mx-auto size-7 text-primary"/><h2 className="mt-3 text-lg font-semibold">{preview ? "Elige los productos de tu carta" : "Pronto encontrarás nuestra carta aquí"}</h2>{preview && <p className="mt-2 text-sm text-muted-foreground">Guarda una selección de productos para verla aquí.</p>}</div>}
      {menu && menu.categories.length > 0 && <>
        <div className={styles.catalogHead}>
          <h2 className={styles.sectionTitle}>La carta</h2>
          <label className={styles.search}><Search size={17} aria-hidden />
            <input value={search} maxLength={120} onChange={event => setSearch(event.target.value)}
              aria-label={activeCategoryId ? "Buscar en esta categoría" : "Buscar en la carta"}
              placeholder={activeCategoryId ? "Buscar en esta categoría" : "Buscar en la carta"} />
          </label>
        </div>
        <div className={styles.categoryBar}>
          <div role="group" aria-label="Categorías" className={styles.categories}>{[{ categoryId: null, name: "Todos" }, ...menu.categories].map((category) =>
            <button key={category.categoryId ?? "all"} type="button" onClick={() => {
              if (activeCategoryId === category.categoryId) return;
              setActiveCategoryId(category.categoryId);
              setSearch("");
              setSearchTerm("");
            }} aria-pressed={activeCategoryId === category.categoryId} className={styles.category}>{category.name}</button>)}</div>
        </div>
          {(selectingSite || catalog.isPending) && <div aria-hidden="true" className={`mt-3 grid gap-2 ${previewPhone ? "" : "md:grid-cols-2"}`}>
            {Array.from({ length: 4 }, (_, index) => <div key={index} className={`h-24 rounded-xl bg-muted ${selectingSite ? "" : "motion-safe:animate-pulse"}`} />)}
          </div>}
          <div className={styles.products}>{products.map((product) => {
            const image = safeImageUrl(product.imageUrl);
            const inCart = quantitiesByProduct.get(product.productId);
            return <article key={product.productId} className={styles.product}>
              <button type="button" aria-label={`Ver ${product.name}`} aria-haspopup="dialog"
                className="absolute inset-0 rounded-xl focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary"
                onClick={event => openDetail(product, event.currentTarget)} />
              <div className={styles.thumbnail}>{image
                // Product image URLs may come from tenant media storage.
                // eslint-disable-next-line @next/next/no-img-element
                ? <img src={image} alt="" loading="lazy" className="h-full w-full object-cover"/>
                : <ChefHat aria-hidden className="size-6 text-primary/55"/>}
                {!!inCart && <span className={styles.inCart}>{formatQuantity.format(inCart)}<span className="sr-only"> en tu pedido</span></span>}
              </div>
              <div className={styles.productBody}><h3 className={styles.productName}>{product.name}</h3>
                {product.description && <p className={styles.description}>{product.description}</p>}
                <p className={styles.price}>{formatCurrency(product.price, product.currencyCode, 2)}</p>
              </div>
                {ordering && product.canOrder && <Button type="button" variant="outline" size="sm" aria-label={`Agregar ${product.name} al pedido`}
                  className="relative size-11 shrink-0 rounded-full border-0 bg-muted p-0 text-foreground hover:bg-primary hover:text-primary-foreground"
                  disabled={cartFull}
                  onClick={event => {
                    if (!product.optionGroups?.length) return addToCart(product);
                    openDetail(product, event.currentTarget);
                  }}><Plus className="h-5 w-5" aria-hidden /></Button>}
              </article>;
          })}</div>
          {catalog.isError && !isFetchNextPageError && <div role="alert" className="mt-6 rounded-xl border p-4 text-center">
            No pudimos cargar los productos. <Button variant="link" onClick={() => void catalog.refetch()}>Reintentar</Button>
          </div>}
          {catalog.isSuccess && !products.length && <div className="mt-8 rounded-[1.75rem] border border-dashed p-12 text-center text-slate-500">
            {activeCategoryId ? "No encontramos productos en esta categoría." : "No encontramos productos en la carta."}
          </div>}
          {hasNextPage && <button ref={nextPageButton} type="button" className="mx-auto mt-8 flex min-h-12 items-center gap-2 rounded-full border bg-white px-6 font-semibold transition hover:border-primary"
            disabled={isFetching || search.trim() !== searchTerm} onClick={() => void fetchNextPage({ cancelRefetch: false })}>
            {catalog.isFetchingNextPage ? "Cargando…" : isFetchNextPageError ? "Reintentar carga" : "Ver más productos"}<ChevronDown className="h-4 w-4" aria-hidden />
          </button>}
      </>}
      {sitePicker}
      {ordering && code && menu && <>
        {cart.length > 0 && <button type="button" onClick={() => setCartOpen(true)}
          className="fixed inset-x-4 bottom-[max(0.75rem,env(safe-area-inset-bottom))] z-20 mx-auto flex min-h-12 max-w-sm items-center justify-between gap-4 rounded-full bg-primary px-5 text-sm font-semibold text-primary-foreground shadow-lg focus-visible:ring-2 focus-visible:ring-primary">
          <span className="flex items-center gap-2.5"><ShoppingBag className="h-5 w-5" /> Ver pedido</span>
          <span aria-live="polite" className="ml-auto">{formatQuantity.format(cartQuantity)} {cartQuantity === 1 ? "unidad" : "unidades"}</span><ChevronRight size={18} aria-hidden />
        </button>}
        <PublicRestaurantOrderCart code={code} open={cartOpen} onOpenChange={setCartOpen}
          lines={cart} onLinesChange={setCart} pickup={!!menu.acceptPickupOrders} delivery={!!menu.acceptDeliveryOrders}
          onEditOptions={(line, trigger) => openDetail(line.product, trigger, line)} />
      </>}
      <Dialog open={!!detail} onOpenChange={open => !open && setDetail(null)}>
        {detail && <DialogContent className={`${styles.theme} ${styles.sheet} z-[1003] flex flex-col gap-0 overflow-hidden bg-card p-0`}
          overlayClassName="z-[1002] bg-slate-950/60" onCloseAutoFocus={event => {
            event.preventDefault();
            detailTrigger.current?.focus({ preventScroll: true });
          }}>
          <div className="min-h-0 overflow-y-auto overscroll-contain">
            {detailImage && <div className="bg-muted">
              {/* eslint-disable-next-line @next/next/no-img-element -- Reutiliza la imagen administrada del catálogo. */}
              <img src={detailImage} alt={`Foto de ${detail.product.name}`} className="block h-[clamp(9rem,32dvh,18rem)] w-full object-cover" />
            </div>}
            <div className="space-y-4 p-5 sm:px-6">
              <DialogHeader className="text-left pr-10">
                <DialogTitle className={styles.sectionTitle}>{detail.product.name}</DialogTitle>
                <DialogDescription className="sr-only">{detail.lineId ? "Edita los adicionales de esta porción." : "Detalle del producto"}</DialogDescription>
              </DialogHeader>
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
            <Button type="button" className="min-h-12 w-full rounded-full" disabled={(!detail.lineId && cartFull) || detail.product.optionGroups?.some(group =>
              detail.options.filter(choice => choice.groupId === group.groupId).length < group.minimum)} onClick={confirmDetail}>
              {detail.lineId ? "Guardar adicionales" : "Agregar al pedido"}
            </Button>
          </div>}
        </DialogContent>}
      </Dialog>
      <footer className="mt-5 flex justify-center border-t py-3 text-sm text-muted-foreground">
        <a href="https://www.auralyapp.co/" target="_blank" rel="noopener noreferrer"
          className="inline-flex min-h-11 items-center gap-2.5 rounded-xl px-3 transition hover:bg-muted focus-visible:ring-2 focus-visible:ring-ring">
          <Image src="/brand/auraly-mark.png" width={27} height={27} alt="" className="rounded-md" />
          <span>Hecho por <strong className="font-semibold text-foreground">Auraly</strong></span>
          <ArrowUpRight className="h-4 w-4 text-muted-foreground" aria-hidden="true" />
        </a>
      </footer>
    </div>
  </main>;
}
