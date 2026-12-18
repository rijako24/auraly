"use client";

import { useMemo } from "react";
import { useQuery } from "@tanstack/react-query";
import { Barcode, CircleDollarSign, Images, Link2, PackagePlus, Tags, Truck } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { ProductPublishedPriceHistory } from "@/components/pricing/product-published-price-history";
import { PendingPriceBadge, PublishedPriceSummary } from "@/components/products/product-price-publisher";
import { ProductFormSection } from "@/components/products/product-create-workspace";
import { ProductImageGallery } from "@/components/products/product-image-gallery";
import { ProductInventoryByWarehouse } from "@/components/products/product-inventory-by-warehouse";
import { ProductRecipePanel } from "@/components/products/product-recipe-panel";
import { productModeCapabilities } from "@/components/products/product-generic-policy";
import { useProductCategories } from "@/hooks/use-products";
import { useProductPricingContext } from "@/hooks/use-pricing";
import { formatCurrency } from "@/lib/utils";
import { productMerchandisingApi } from "@/services/api/product-merchandising";
import { productsApi, type Product } from "@/services/api/products";
import { taxProfilesApi } from "@/services/api/tax-profiles";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";

export function ProductOverview({ product, channelTiers }: { product: Product; channelTiers?: React.ReactNode }) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const canReadPriceHistory = useAuthStore((state) => state.user?.permissions.includes("pricing.history.read") ?? false);
  const detail = useQuery({ queryKey: ["catalog-product", businessId, product.productId], queryFn: () => productsApi.getCatalog(product.productId), enabled: !!businessId });
  const merchandising = useQuery({ queryKey: ["product-merchandising", product.productId], queryFn: () => productMerchandisingApi.get(product.productId) });
  const pricing = useProductPricingContext(product.productId, merchandising.isSuccess && !merchandising.data.isGenericProduct);
  const brands = useQuery({ queryKey: ["product-brands"], queryFn: productMerchandisingApi.brands });
  const units = useQuery({ queryKey: ["product-units"], queryFn: productMerchandisingApi.units });
  const taxes = useQuery({ queryKey: ["tax-profiles"], queryFn: () => taxProfilesApi.list(false) });
  const categories = useProductCategories(false);
  const info = detail.data;
  const merch = merchandising.data;
  const capabilities = productModeCapabilities(merch?.isGenericProduct ?? info?.isGenericProduct ?? false);
  const brand = brands.data?.find((item) => item.productBrandId === merch?.productBrandId);
  const unit = units.data?.find((item) => item.code === merch?.baseUnitCode);
  const salesTax = taxes.data?.find((item) => item.taxProfileId === info?.salesTaxProfileId);
  const purchaseTax = taxes.data?.find((item) => item.taxProfileId === info?.purchaseTaxProfileId);
  const classification = useMemo(() => categoryChain(categories.data ?? [], merch?.productCategoryId ?? null), [categories.data, merch?.productCategoryId]);
  const isLoading = detail.isLoading || merchandising.isLoading || (capabilities.catalogPricing && pricing.isLoading);
  const publication = pricing.data?.publicationComparison;

  if (isLoading) return <div className="space-y-5">{Array.from({ length: 4 }).map((_, index) => <div key={index} className="h-44 animate-pulse rounded-2xl bg-muted" />)}</div>;

  return <div className="space-y-5">
    {(detail.isError || merchandising.isError) && <div className="rounded-2xl border border-amber-300 bg-amber-50 p-4 text-sm text-amber-950">No fue posible cargar toda la ficha del producto. Reintenta antes de editar.</div>}

    <ProductFormSection id="product-identity" icon={PackagePlus} title="Identidad" description="Lo que el equipo usa para encontrar y reconocer el producto.">
      <div className="grid gap-4 md:grid-cols-3">
        <Summary label="Nombre" value={product.name} />
        <Summary label="Referencia" value={info?.reference ?? product.reference ?? product.sku ?? "Sin referencia"} />
        <Summary label="Descripción" value={info?.description ?? product.description ?? "Sin descripción"} />
        <Summary label="Código interno" value={product.productCode || "Generado por Auraly"} />
        <Summary label="Estado" value={product.isActive ? "Activo" : "Inactivo"} />
        <Summary label="Uso" value={info?.isIngredient ? "Ingrediente · no vendible" : "Producto vendible"} />
      </div>
    </ProductFormSection>

    {info && (!info.isIngredient || info.manageInventory) && !(merch?.isGenericProduct ?? info.isGenericProduct) && <ProductRecipePanel productId={product.productId} managesInventory={info.manageInventory} />}

    <ProductFormSection id="product-classification" icon={Tags} title="Clasificación, marca y unidad" description="La ruta comercial y la unidad real en la que se vende.">
      <div className="grid gap-4 md:grid-cols-2 xl:grid-cols-4">
        {["Area", "Linea", "Grupo", "Subgrupo"].map((label, index) => <Summary key={label} label={label} value={classification[index]?.name ?? "Sin asignar"} />)}
      </div>
      <div className="mt-4 grid gap-4 md:grid-cols-3">
        <Summary label="Color" value={merch?.productColorName ?? "Sin especificar"} />
        <Summary label="Talla" value={merch?.productSizeName ?? "Sin especificar"} />
        <Summary label="Marca" value={brand?.name ?? "Sin marca"} />
        <Summary label="Unidad en la que se vende" value={unit ? `${unit.name} - ${unit.symbol}` : merch?.baseUnitCode ?? "Sin unidad"} />
        {merch?.purchasePackage?.code && <Summary label="Empaque de compra" value={`${merch.purchasePackage.code} · ${merch.purchasePackage.unitsPerPackage?.toLocaleString("es-CO", { maximumFractionDigits: 6 })} ${unit?.symbol ?? merch.baseUnitCode}`} />}
        <Summary label="Peso del producto" value={merch?.unitGrossWeightKg ? `${new Intl.NumberFormat("es-CO", { maximumFractionDigits: 6 }).format(merch.unitGrossWeightKg)} kg` : "Sin registrar"} />
      </div>
    </ProductFormSection>

    <ProductFormSection id="product-sale" icon={Barcode} title="Captura, cantidad y balanza" description="Códigos de barras y reglas usadas al vender y mover el producto.">
      <div className="flex flex-wrap gap-2">
        {(merch?.barcodes ?? []).length ? merch!.barcodes.map((code) => <Badge key={code.value} variant={code.isPrimary ? "default" : "secondary"}>{code.value}{code.isPrimary ? " - Principal" : ""}</Badge>) : <p className="text-sm text-muted-foreground">No tiene codigos de barras asignados.</p>}
      </div>
      <div className="mt-4 grid gap-3 md:grid-cols-3">
        <Summary label="Controla inventario" value={info?.manageInventory ? "Sí, controla saldo por bodega" : "No controla saldo"} />
        <Summary label="Cantidad de venta" value={merch?.allowsFractionalSale ? "Permite cantidades decimales" : "Solo cantidades completas"} />
        <Summary label="Balanza" value={merch?.isWeighable ? `Habilitada${merch.scale?.scaleCode ? ` - codigo ${merch.scale.scaleCode}` : ""}` : "No utiliza balanza"} />
      </div>
      {capabilities.inventory && <div className="mt-5"><ProductInventoryByWarehouse productId={product.productId} manageInventory={info?.manageInventory ?? product.manageStock} /></div>}
    </ProductFormSection>

    {capabilities.family && <ProductFormSection id="product-family" icon={Link2} title="Familia de productos" description="Presentaciones, colores o tallas vinculados a este producto.">
      {merch?.link && <div className="rounded-xl border bg-muted/20 p-4 text-sm"><p>Producto principal: <strong>{merch.link.parentProductName}</strong></p><p className="mt-1 text-xs text-muted-foreground">Inventario {merch.link.sharesInventory ? `x ${merch.link.inventoryFactor}` : "propio"} · costo {merch.link.sharesPrice ? `x ${merch.link.priceFactor}` : "propio"} · conversión {merch.link.allowsConversion ? `x ${merch.link.conversionFactor}` : "no habilitada"}</p></div>}
      {!merch?.link && (merch?.linkedProducts?.length ?? 0) > 0 && <div className="space-y-2">{merch!.linkedProducts.map((linked) => <div key={linked.childProductId} className="rounded-lg border bg-background p-3 text-sm"><strong>{linked.childProductName}</strong><p className="text-xs text-muted-foreground">{linked.childProductCode} · inventario {linked.sharesInventory ? `x ${linked.inventoryFactor}` : "propio"} · costo {linked.sharesPrice ? `x ${linked.priceFactor}` : "propio"} · conversión {linked.allowsConversion ? `x ${linked.conversionFactor}` : "no habilitada"}</p></div>)}</div>}
      {!merch?.link && (merch?.linkedProducts?.length ?? 0) === 0 && <div className="rounded-xl border border-dashed p-5 text-center text-sm text-muted-foreground">Todavía no hay productos vinculados a esta familia.</div>}
      {(merch?.linkedProducts?.some((item) => item.allowsConversion) || merch?.link?.allowsConversion) && <div className="mt-3 rounded-xl border border-emerald-200 bg-emerald-50/60 p-4"><p className="text-xs text-emerald-900/70">Merma máxima permitida en conversiones</p><p className="mt-1 font-semibold">{merch?.conversionMaximumLossPercent ?? 0} %</p></div>}
    </ProductFormSection>}

    {capabilities.supplier && <ProductFormSection id="product-supplier" icon={Truck} title="Proveedor principal" description="Proveedor y código con el que identifica el producto.">
      {(info?.suppliers ?? []).length ? <div className="grid gap-3 md:grid-cols-2">{info!.suppliers!.map((supplier) => <div key={supplier.supplierId} className="rounded-xl border p-4"><div className="flex items-center justify-between gap-3"><strong>{supplier.name}</strong>{supplier.isPrimary && <Badge>Principal</Badge>}</div>{supplier.supplierProductCode && <p className="mt-2 text-xs text-muted-foreground">{supplier.supplierProductCode}</p>}<p className="mt-1 text-xs text-muted-foreground">Costo {formatCurrency(supplier.baseUnitCost)}</p></div>)}</div> : <p className="text-sm text-muted-foreground">No tiene proveedores asociados.</p>}
    </ProductFormSection>}

    <ProductFormSection id="product-taxes" icon={CircleDollarSign} title="IVA, costo y precio" description="El IVA se incluye en el precio de venta; publicar sigue siendo una decisión explícita.">
      {capabilities.catalogPricing && pricing.data?.isCostLinked && <div className="mb-4 rounded-xl border border-amber-300 bg-amber-50 p-4 text-sm text-amber-950">
        <strong>El costo está vinculado a {pricing.data.costSourceProductName ?? "su producto principal"}.</strong>
        <p className="mt-1 text-xs">Se calcula con el factor {pricing.data.costFactor?.toLocaleString("es-CO") ?? "configurado"} y no se puede editar desde este producto. Su margen, precio preparado y precio público siguen siendo independientes.</p>
      </div>}
      <div className="grid grid-cols-2 gap-3 lg:grid-cols-4">
        <Summary label="IVA de venta" value={salesTax ? `${salesTax.name} - ${salesTax.rate}%` : "Sin configurar"} />
        {capabilities.purchaseTax && <Summary label="IVA de compra" value={purchaseTax ? `${purchaseTax.name} - ${purchaseTax.rate}%` : "Sin configurar"} />}
        {capabilities.purchaseTax && <Summary label="Tratamiento IVA compra" value={taxTreatment(info?.purchaseTaxTreatment)} />}
        {capabilities.catalogPricing && (publication ? <>
          <Summary label="Costo base" value={publication.pending.cost == null ? "—" : formatCurrency(publication.pending.cost, "COP", 6)} />
          <Summary label="Margen" value={publication.pending.marginPercent == null ? "Sin calcular" : publication.pending.marginPercent.toLocaleString("es-CO", { maximumFractionDigits: 4 }) + " %"} />
          <Summary label="Precio de venta preparado" value={formatCurrency(publication.pending.price, "COP", 4)} pending accent />
        </> : <>
          <Summary label="Costo base" value={pricing.data?.costBasisAmount == null ? "—" : formatCurrency(pricing.data.costBasisAmount)} />
          <Summary label="Margen" value={pricing.data?.currentMarginPercent == null ? "Sin calcular" : `${pricing.data.currentMarginPercent.toLocaleString("es-CO")}%`} />
          {pricing.data && pricing.data.preparedSalePrice !== pricing.data.publicSalePrice &&
            <Summary label="Precio preparado" value={formatCurrency(pricing.data.preparedSalePrice, "COP", 4)} />}
          <Summary label="Precio publicado" value={formatCurrency(pricing.data?.publicSalePrice ?? product.unitPrice, "COP", 4)} accent />
        </>)}
      </div>
      {capabilities.catalogPricing && publication && <div className="mt-3"><PublishedPriceSummary published={publication.published} /></div>}
    </ProductFormSection>
    {capabilities.catalogPricing && !product.isIngredient && channelTiers}
    {canReadPriceHistory && capabilities.catalogPricing && <ProductPublishedPriceHistory productId={product.productId} />}
    <ProductFormSection id="product-images" icon={Images} title="Imágenes del producto" description="La portada y las demás vistas disponibles para reconocerlo.">
      <ProductImageGallery productId={product.productId} readOnly />
    </ProductFormSection>
  </div>;
}

function Summary({ label, value, accent = false, pending = false }: { label: string; value: string; accent?: boolean; pending?: boolean }) {
  return <div className={`rounded-xl border p-4 ${accent ? "border-emerald-300 bg-emerald-50" : "bg-muted/10"} ${pending ? "col-span-2 sm:col-span-1" : ""}`}>
    {pending && <PendingPriceBadge />}
    <p className="text-xs text-muted-foreground">{label}</p>
    <p className="mt-1 font-semibold">{value}</p>
  </div>;
}
function taxTreatment(value?: string | null) { if (value === "CapitalizedCost") return "Mayor valor del costo"; if (value === "NotApplicable") return "No aplica"; return "IVA descontable"; }
function categoryChain(categories: Array<{ productCategoryId: string; parentProductCategoryId: string | null; depth: number; name: string }>, selectedId: string | null) { const byId = new Map(categories.map((item) => [item.productCategoryId, item])); const result: typeof categories = []; let current = selectedId ? byId.get(selectedId) : undefined; while (current) { result.unshift(current); current = current.parentProductCategoryId ? byId.get(current.parentProductCategoryId) : undefined; } return result; }
