import { test, expect } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { realAccountingContext } from './support/real-accounting-workspace';
import type { Product, CatalogProductDetail } from '../src/services/api/products';
import type { PriceSegmentItem, PriceSegmentSummary } from '../src/services/api/price-segments';
import type { PagedResponse } from '../src/types/api';
test('DEV canales: editor, sincronizacion por escala, precio y costo', async ({ page }) => {
    test.skip(process.env.AURALY_E2E_TARGET !== 'dev', 'Requiere AURALY DEV autorizado.');
    test.setTimeout(480000);
    const ctx = await realAccountingContext(page), api = '/api/commerce/v1', suffix = randomUUID().slice(0, 8);
    const runtime = await ctx.scopedJson<{
        build: string;
    }>('GET', '/api/health');
    const name = `Producto QA Precios ${suffix}`, channelName = `Canal QA Precios ${suffix}`;
    const catalogRequest = page.waitForResponse(r => r.request().method() === 'GET' && new URL(r.url()).pathname === '/api/businesses/' + ctx.businessId + '/products' && !new URL(r.url()).searchParams.get('search'));
    await page.goto('/dashboard/products');
    const catalogPage: PagedResponse<Product> = await (await catalogRequest).json();
    await page.getByRole('button', { name: 'Nuevo producto', exact: true }).click();
    const productDialog = page.getByRole('dialog');
    await productDialog.getByPlaceholder('Nombre claro para venta y búsqueda').fill(name);
    await productDialog.getByPlaceholder('Referencia del fabricante').fill(`QA-PRC-${suffix}`);
    for (const label of ['Proveedor principal *', 'IVA de venta *', 'IVA de compra *']) {
        const combo = productDialog.getByText(label, { exact: true }).locator('..').getByRole('combobox');
        await expect(combo).toBeEnabled();
        await combo.click();
        await page.getByRole('option').first().click();
    }
    await productDialog.getByText(/^Costo base \*/).locator('..').locator('input').fill('10000');
    await productDialog.getByText(/^Margen sobre el precio antes de IVA \*/).locator('..').locator('input').fill('20');
    await productDialog.getByText('Control de inventario', { exact: true }).locator('../..').getByRole('switch').setChecked(false);
    await productDialog.getByText('Permitir venta fraccionada', { exact: true }).locator('../..').getByRole('switch').setChecked(true);
    const productChannel = `QA escala desde producto ${suffix}`;
    await productDialog.getByRole('button', { name: 'Agregar escala' }).click();
    await productDialog.getByRole('combobox', { name: 'Canal de precios por cantidad' }).click();
    await page.getByPlaceholder('Buscar canal').fill(productChannel);
    await page.getByRole('option', { name: `Crear «${productChannel}»` }).click();
    await productDialog.getByLabel('Desde', { exact: true }).fill('2');
    await productDialog.getByLabel(/^Precio con IVA/).fill('20000');
    const created = page.waitForResponse(r => r.request().method() === 'POST' && new URL(r.url()).pathname === api + '/products');
    await productDialog.getByRole('button', { name: 'Crear producto', exact: true }).click();
    const productResponse = await created;
    expect(productResponse.ok(), await productResponse.text()).toBe(true);
    const product: CatalogProductDetail = await productResponse.json();
    await expect(productDialog).toBeHidden();
    expect(product.channelTiers?.rows).toMatchObject([
        { channelName: productChannel, minimumQuantity: 2, amount: 20000 }
    ]);
    await page.getByPlaceholder('Buscar por nombre o SKU').fill(name);
    await page.getByRole('row').filter({ hasText: name }).click();
    const tierProductDialog = page.getByRole('dialog', { name });
    const tierTable = tierProductDialog.getByRole('region', { name: 'Canales de precio por cantidad' }).getByRole('table');
    await expect(tierTable.getByRole('row', {name: new RegExp(productChannel)})).toContainText(/20\D*000/);
    await tierProductDialog.getByRole('button', { name: 'Editar información' }).click();
    await expect(tierProductDialog.getByRole('button', { name: 'Nueva unidad de venta' })).toBeVisible({ timeout: 60000 });
    for (const label of ['IVA de venta *', 'IVA de compra *']) {
        await expect(tierProductDialog.getByText(label, { exact: true }).locator('..').getByRole('combobox')).toHaveText(/%/, { timeout: 60000 });
    }
    await expect(tierProductDialog.getByRole('textbox', { name: 'Costo base *' })).toHaveValue(/10\D*000/);
    await expect(tierProductDialog.getByText('Todavía no hay componentes configurados.')).toBeVisible();
    await expect(tierProductDialog.getByRole('combobox', { name: 'Canal de precios por cantidad' })).toHaveText(productChannel);
    await expect(tierProductDialog.getByRole('combobox', { name: 'Canal de precios por cantidad' })).toBeEnabled();
    const movedChannel = `QA escala reasignada ${suffix}`;
    await tierProductDialog.getByRole('combobox', { name: 'Canal de precios por cantidad' }).click();
    await page.getByPlaceholder('Buscar canal').fill(movedChannel);
    await page.getByRole('option', { name: `Crear «${movedChannel}»` }).click();
    const tierPrice = tierProductDialog.getByRole('textbox', { name: 'Precio con IVA' });
    const tierMargin = tierProductDialog.getByRole('textbox', { name: 'Margen %' });
    await tierPrice.fill('22000');
    await tierMargin.fill('10');
    await tierMargin.fill('');
    await expect(tierPrice).toHaveValue(/10\D*000/);
    const productSaved = page.waitForResponse(r => r.request().method() === 'PUT' && new URL(r.url()).pathname === api + '/products/' + product.productId);
    await tierProductDialog.getByRole('button', { name: 'Guardar producto' }).click();
    const productSaveResponse = await productSaved;
    expect(productSaveResponse.ok(), await productSaveResponse.text()).toBe(true);
    const updatedProduct: CatalogProductDetail = await productSaveResponse.json();
    expect(updatedProduct.channelTiers?.rows).toMatchObject([
        { channelName: movedChannel, minimumQuantity: 2, amount: 10000, targetMarginPercent: 0 }
    ]);
    await expect(tierProductDialog).toBeHidden();
    const prepare = async (cost: number) => ctx.scopedJson('PUT', `${api}/pricing/products/${product.productId}/prepared-price`, { inputMode: 'Margin', targetMarginPercent: 20, salePrice: null, roundingIncrement: 1, roundingMode: 'Nearest', costBasisAmount: cost });
    const publish = async () => ctx.scopedJson('POST', `${api}/pricing/publish`, { productIds: [product.productId] });
    await prepare(3000);
    await publish();
    await page.goto('/dashboard/products/price-segments');
    await page.getByRole('button', { name: 'Nuevo canal', exact: true }).click();
    const create = page.getByRole('dialog', { name: 'Nuevo canal de precios', exact: true });
    await create.getByText('Nombre *', { exact: true }).locator('..').getByRole('textbox').fill(channelName);
    await create.getByRole('checkbox', { name: 'Sincronizar precio de todos los productos', exact: true }).check();
    const lookupRequest = page.waitForResponse(r => r.request().method() === 'GET' && new URL(r.url()).pathname === '/api/businesses/' + ctx.businessId + '/products' && new URL(r.url()).searchParams.get('search') === product.productCode);
    await create.getByPlaceholder(/Código interno/).fill(product.productCode);
    const lookupResponse = await lookupRequest;
    expect(lookupResponse.ok()).toBe(true);
    const lookupPage: PagedResponse<Product> = await lookupResponse.json();
    expect(lookupPage.items.some(value => value.productId === product.productId)).toBe(true);
    expect(lookupPage.items.length).toBeLessThanOrEqual(10);
    await lookupResponse.finished();
    const lookupTiming = lookupResponse.request().timing();
    const lookupMilliseconds = lookupTiming.responseEnd - lookupTiming.requestStart;
    await page.getByRole('option').filter({ hasText: name }).click();
    const tiers = page.getByRole('dialog', { name: 'Precios por cantidad', exact: true });
    await expect(tiers.getByText(/Costo base de la sede:/)).toContainText('3.000');
    for (const [index, minimum, margin] of [[0, 1, 50], [1, 5, 25]]) {
        if (index)
            await tiers.getByRole('button', { name: 'Agregar otro precio', exact: true }).click();
        const scale = tiers.getByRole('group', { name: `Escala ${index + 1}`, exact: true });
        await scale.getByLabel('Cantidad mínima *', { exact: true }).fill(String(minimum));
        const percent = scale.getByLabel('Margen (%)', { exact: true });
        await percent.fill(String(margin));
        await expect(percent).toBeFocused();
    }
    await tiers.getByRole('button', { name: 'Agregar precios', exact: true }).click();
    const channelCreated = page.waitForResponse(r => r.request().method() === 'POST' && new URL(r.url()).pathname === api + '/pricing/segments');
    await create.getByRole('button', { name: 'Crear canal · 2 precios', exact: true }).click();
    const channelResponse = await channelCreated;
    expect(channelResponse.ok(), await channelResponse.text()).toBe(true);
    const channel: PriceSegmentSummary = await channelResponse.json();
    await expect(create).toBeHidden();
    const items = async () => ctx.scopedJson<PriceSegmentItem[]>('GET', `${api}/pricing/segments/${channel.id}/items`);
    const initial = await items();
    expect(initial.map(x => x.targetMarginPercent)).toEqual([50, 25]);
    expect(initial.map(x => x.autoUpdatePrice)).toEqual([true, true]);
    await prepare(6000);
    expect((await items()).map(x => x.amount)).toEqual(initial.map(x => x.amount));
    await publish();
    const updated = await items();
    expect(updated.map(x => x.amount)).toEqual(initial.map(x => x.amount * 2));
    expect(updated.map(x => x.targetMarginPercent)).toEqual([50, 25]);
    const cost: {
        costBasisAmount: number;
        salesTaxRate: number;
    } = await ctx.scopedJson('GET', `${api}/pricing/segments/products/${product.productId}/cost`);
    expect(cost.costBasisAmount).toBe(6000);
    expect(cost.salesTaxRate).toBe(0);
    await page.reload();
    await page.getByPlaceholder('Buscar por nombre', { exact: true }).fill(channelName);
    await page.getByRole('cell', { name: channelName, exact: true }).click();
    const detail = page.getByRole('dialog', { name: channelName, exact: true });
    await expect(detail.getByRole('table', { name: `Escalas de ${name}` }).locator('tbody tr')).toHaveCount(2);
    await detail.getByRole('button', { name: 'Editar canal', exact: true }).click();
    const edit = page.getByRole('dialog', { name: 'Editar canal de precios', exact: true });
    await edit.getByRole('checkbox', { name: `Sincronizar ${name} desde 5 unidades`, exact: true }).uncheck();
    const settings = page.waitForResponse(r => r.request().method() === 'PUT' && new URL(r.url()).pathname === `${api}/pricing/segments/${channel.id}/settings`);
    await edit.getByRole('button', { name: 'Guardar canal', exact: true }).click();
    expect((await settings).ok()).toBe(true);
    await detail.getByRole('button', { name: 'Editar canal', exact: true }).click();
    const editProduct = edit.getByRole('button', { name: `Editar precios de ${name}`, exact: true });
    await expect(editProduct).toHaveCount(1);
    await editProduct.click();
    const item = page.getByRole('dialog', { name: 'Editar precios por cantidad', exact: true });
    await expect(item.getByRole('group', { name: /^Escala/ })).toHaveCount(2);
    const firstScale = item.getByRole('group', { name: 'Escala 1', exact: true });
    const secondScale = item.getByRole('group', { name: 'Escala 2', exact: true });
    const manualPrice = firstScale.getByLabel('Precio *', { exact: true });
    await manualPrice.fill('15000');
    await expect(manualPrice).toBeFocused();
    await expect(firstScale.getByLabel('Margen (%)', { exact: true })).toHaveValue('60');
    await secondScale.getByLabel('Cantidad mínima *', { exact: true }).fill('6');
    await item.getByRole('button', { name: 'Aplicar cambios', exact: true }).click();
    await expect(item).toBeHidden();
    expect((await items()).map(x => x.minimumQuantity)).toEqual([1, 5]);
    const saved = page.waitForResponse(r => r.request().method() === 'PUT' && new URL(r.url()).pathname === `${api}/pricing/segments/${channel.id}/settings`);
    await edit.getByRole('button', { name: 'Guardar canal', exact: true }).click();
    const saveResponse = await saved;
    expect(saveResponse.ok(), await saveResponse.text()).toBe(true);
    await expect(detail).toBeVisible();
    const edited = await items();
    expect(edited.map(x => x.minimumQuantity)).toEqual([1, 6]);
    expect(edited.map(x => x.amount)).toEqual([15000, 8000]);
    expect(edited.map(x => x.targetMarginPercent)).toEqual([60, 25]);
    await page.keyboard.press('Escape');
    await prepare(9000);
    expect((await items()).map(x => x.amount)).toEqual([15000, 8000]);
    await publish();
    const mixed = await items();
    expect(mixed.map(x => x.amount)).toEqual([22500, 8000]);
    expect(mixed.map(x => x.autoUpdatePrice)).toEqual([true, false]);
    async function setAll(enabled: boolean) {
        await page.goto('/dashboard/products/price-segments');
        await page.getByPlaceholder('Buscar por nombre', { exact: true }).fill(channelName);
        await page.getByRole('cell', { name: channelName, exact: true }).click();
        await page.getByRole('dialog', { name: channelName, exact: true }).getByRole('button', { name: 'Editar canal', exact: true }).click();
        const editor = page.getByRole('dialog', { name: 'Editar canal de precios', exact: true }), all = editor.getByRole('checkbox', { name: 'Sincronizar precio de todos los productos', exact: true });
        await expect(all).toBeEnabled();
        if (await all.getAttribute('data-state') === 'indeterminate') {
            await all.click();
            await expect(all).toHaveAttribute('data-state', 'checked');
        }
        if ((await all.getAttribute('data-state') === 'checked') !== enabled)
            await all.click();
        await expect(all).toHaveAttribute('data-state', enabled ? 'checked' : 'unchecked');
        const changed = page.waitForResponse(r => r.request().method() === 'PUT' && new URL(r.url()).pathname === `${api}/pricing/segments/${channel.id}/settings`);
        await editor.getByRole('button', { name: 'Guardar canal', exact: true }).click();
        const response = await changed;
        expect(response.ok()).toBe(true);
        expect(response.request().postDataJSON().autoUpdatePrice).toBe(enabled);
        await expect(editor).toBeHidden();
        await page.getByRole('dialog', { name: channelName, exact: true }).getByRole('button', { name: 'Cerrar', exact: true }).click();
        expect((await items()).every(value => value.autoUpdatePrice === enabled)).toBe(true);
    }
    await setAll(false);
    await prepare(3000);
    await publish();
    const fixed = await items();
    expect(fixed.map(x => x.amount)).toEqual([22500, 8000]);
    expect(fixed.map(x => x.autoUpdatePrice)).toEqual([false, false]);
    await setAll(true);
    expect((await items()).map(x => x.amount)).toEqual([22500, 8000]);
    await prepare(6000);
    await publish();
    const final = await items();
    expect(final.map(x => x.amount)).toEqual([15000, 8000]);
    expect(final.map(x => x.targetMarginPercent)).toEqual([60, 25]);
    expect(final.map(x => x.autoUpdatePrice)).toEqual([true, true]);
    // The channel created from Products belongs to the AURALY/Tienda price group in DEV.
    const channelId = updatedProduct.channelTiers!.rows[0].channelId;
    const optionsPath = api + '/pricing/segments/tier-options?search=' + encodeURIComponent(movedChannel);
    for (const [site, expected] of [
        [ctx.businessId, [channelId]],
        ['2b8de478-3bce-4f28-b66d-3e53e5dc2c36', [channelId]], // Tienda
        ['b24a3ab4-a226-4dab-bc0c-4d634e34c3fb', []], // Bar
    ] as const) {
        const options = await ctx.scopedJson<{ items: { id: string }[] }>(
            'GET', optionsPath, undefined, { 'X-Business-Id': site });
        expect(options.items.map(option => option.id)).toEqual(expected);
    }
    await page.reload();
    await page.getByPlaceholder('Buscar por nombre', { exact: true }).fill(channelName);
    await page.getByRole('cell', { name: channelName, exact: true }).click();
    await page.setViewportSize({ width: 1366, height: 768 });
    await page.screenshot({ path: test.info().outputPath('pricing-1366.png'), fullPage: true });
    await page.setViewportSize({ width: 390, height: 844 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    await page.screenshot({ path: test.info().outputPath('pricing-390.png'), fullPage: true });
    writeFileSync(test.info().outputPath('pricing-proof.json'), JSON.stringify({ at: new Date().toISOString(), environment: 'AURALY DEV', apiBuild: runtime.build, realBrowser: true, realBackend: true, productId: product.productId, productCode: product.productCode, productName: name, channelId: channel.id, initial, updated, edited, mixed, fixed, final, pendingPreparationDidNotReprice: true, manualPriceCapturedMargin: 60, productCodeSearch: { catalogTotal: catalogPage.totalCount, pageSize: lookupPage.pageSize, matches: lookupPage.totalCount, returned: lookupPage.items.length, milliseconds: lookupMilliseconds }, allDisabledKeepsPrices: true, reEnabledPublishesOnlyLater: true, productionWrites: 0 }, null, 2));
});
