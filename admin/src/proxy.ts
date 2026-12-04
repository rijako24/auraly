import { NextResponse } from "next/server";
import type { NextRequest } from "next/server";
import { AUTH_COOKIE_NAMES } from "@/lib/auth-cookies";
import { buildLoginRedirect } from "@/lib/login-redirect";
import { compactRestaurantMenuCode, isPublicRestaurantPath } from "@/lib/restaurant-links";

const PUBLIC_PATHS = ["/login", "/register", "/forgot-password", "/reset-password", "/activate", "/pos"];

export function proxy(request: NextRequest) {
  const { pathname } = request.nextUrl;
  const legacyMenu = /^\/menu\/([^/]+)\/?$/.exec(pathname);
  const menuCode = legacyMenu && compactRestaurantMenuCode(legacyMenu[1]);
  if (menuCode) return NextResponse.redirect(new URL(`/m/${menuCode}`, request.url), 307);

  if (
    PUBLIC_PATHS.some((p) => pathname.startsWith(p)) ||
    isPublicRestaurantPath(pathname) ||
    pathname === "/" ||
    pathname.startsWith("/_next") ||
    pathname.startsWith("/api") ||
    pathname.includes(".")
  ) {
    return NextResponse.next();
  }

  const hasToken = request.cookies.has(AUTH_COOKIE_NAMES.accessToken);

  if (!hasToken) {
    return NextResponse.redirect(new URL(buildLoginRedirect(pathname, request.nextUrl.search), request.url));
  }

  return NextResponse.next();
}

export const config = {
  matcher: ["/((?!_next/static|_next/image|favicon.ico).*)"],
};
