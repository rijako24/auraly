import { createHash } from "node:crypto";

const orderNumberPattern = /^PED-[A-Z0-9-]{1,40}$/;
const guidPattern = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i;
const openOrder = 'window.location.replace(document.getElementById("open-order").href);';

const headers = {
  "Cache-Control": "no-store",
  "Content-Security-Policy": `default-src 'none'; script-src 'sha256-${createHash("sha256").update(openOrder).digest("base64")}'; base-uri 'none'; frame-ancestors 'none'`,
  "Referrer-Policy": "no-referrer",
  "X-Content-Type-Options": "nosniff",
  "X-Robots-Tag": "noindex, nofollow",
};

export async function GET(request: Request, { params }: { params: Promise<{ orderNumber: string }> }) {
  const { orderNumber } = await params;
  const source = new URL(request.url).searchParams;
  const detail = new URLSearchParams();
  for (const key of ["orderId", "tenantId", "businessId"]) {
    detail.set(key, source.get(key) ?? "");
  }
  if (!orderNumberPattern.test(orderNumber) || !Array.from(detail.values()).every(value => guidPattern.test(value))) {
    return new Response("El enlace del pedido no es válido.", { status: 400, headers });
  }

  const title = `Pedido ${orderNumber}`;
  const description = "Consulta el pedido en el panel del restaurante.";
  const href = `/dashboard/orders?${detail.toString().replaceAll("&", "&amp;")}`;
  // Return the share metadata directly so crawlers never reach the branded login page.
  return new Response(`<!doctype html>
<html lang="es">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>${title}</title>
  <meta name="description" content="${description}">
  <meta property="og:title" content="${title}">
  <meta property="og:description" content="${description}">
</head>
<body>
  <main><h1>${title}</h1><a id="open-order" href="${href}">Abrir pedido</a></main>
  <script>${openOrder}</script>
</body>
</html>`, { headers: { ...headers, "Content-Type": "text/html; charset=utf-8" } });
}
