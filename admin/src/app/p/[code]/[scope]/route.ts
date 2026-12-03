import { createHash } from "node:crypto";
import { isRestaurantOrderNumber, readRestaurantOrderScope } from "@/lib/restaurant-links";

const openOrder = 'window.location.replace(document.getElementById("open-order").href);';

const headers = {
  "Cache-Control": "no-store",
  "Content-Security-Policy": `default-src 'none'; script-src 'sha256-${createHash("sha256").update(openOrder).digest("base64")}'; base-uri 'none'; frame-ancestors 'none'`,
  "Referrer-Policy": "no-referrer",
  "X-Content-Type-Options": "nosniff",
  "X-Robots-Tag": "noindex, nofollow",
};

export async function GET(_request: Request, { params }: { params: Promise<{ code: string; scope: string }> }) {
  const { code: orderNumber, scope } = await params;
  const detail = readRestaurantOrderScope(scope);
  if (!isRestaurantOrderNumber(orderNumber) || !detail) {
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
