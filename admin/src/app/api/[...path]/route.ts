import { NextRequest, NextResponse } from "next/server";
import { AUTH_COOKIE_NAMES } from "@/lib/auth-cookies";
import { BackendProxyBodyLimitError, readBackendProxyBody } from "@/lib/backend-proxy-body";
import { buildBackendProxyHeaders } from "@/lib/backend-proxy-headers";
import { getBackendRequestUrl } from "@/lib/backend-request-url";

export async function GET(
  request: NextRequest,
  { params }: { params: Promise<{ path: string[] }> }
) {
  const { path } = await params;
  return proxy(request, path, "GET");
}

export async function POST(
  request: NextRequest,
  { params }: { params: Promise<{ path: string[] }> }
) {
  const { path } = await params;
  return proxy(request, path, "POST");
}

export async function PUT(
  request: NextRequest,
  { params }: { params: Promise<{ path: string[] }> }
) {
  const { path } = await params;
  return proxy(request, path, "PUT");
}

export async function PATCH(
  request: NextRequest,
  { params }: { params: Promise<{ path: string[] }> }
) {
  const { path } = await params;
  return proxy(request, path, "PATCH");
}

export async function DELETE(
  request: NextRequest,
  { params }: { params: Promise<{ path: string[] }> }
) {
  const { path } = await params;
  return proxy(request, path, "DELETE");
}

async function proxy(
  request: NextRequest,
  pathSegments: string[],
  method: string
) {
  const path = pathSegments.join("/");
  const searchParams = request.nextUrl.searchParams.toString();
  const url = getBackendRequestUrl(path, searchParams);

  const publicMenu = /^public\/v1\/restaurant-menus(?:\/|$)/.test(path);
  const accessToken = publicMenu ? undefined : request.cookies.get(AUTH_COOKIE_NAMES.accessToken)?.value;
  const authenticationClientId = publicMenu ? undefined : request.cookies.get(
    AUTH_COOKIE_NAMES.clientId,
  )?.value;
  const headers = buildBackendProxyHeaders(
    request.headers,
    accessToken,
    authenticationClientId,
  );

  const reportRead = path.startsWith("commerce/v1/sales-reports/");
  const installerDownload = path === "commerce/v1/pos/installer/download";
  const publicMenuOrder = method === "POST" &&
    /^public\/v1\/restaurant-menus\/[^/]+\/orders(?:\/quote)?$/.test(path);
  const cancellableRead = reportRead || (publicMenuOrder && path.endsWith("/quote"));

  try {
    const maxBodySize = publicMenuOrder ? 32_768
      : path === "commerce/v1/restaurant/digital-menu/cover" ? 8 * 1024 * 1024 + 65_536 : undefined;
    const body = await readBackendProxyBody(request, method, maxBodySize);
    const res = await fetch(url, {
      method,
      headers,
      body,
      signal: cancellableRead ? request.signal : undefined,
      redirect: installerDownload ? "manual" : "follow",
    });

    const responseHeaders = new Headers();
    for (const name of [
      "content-type",
      "content-disposition",
      "content-length",
      "cache-control",
      "accept-ranges",
      "etag",
      "last-modified",
    ]) {
      const value = res.headers.get(name);
      if (value) responseHeaders.set(name, value);
    }
    if (installerDownload) {
      const location = res.headers.get("location");
      if (location) responseHeaders.set("location", location);
    }

    return new NextResponse(res.body, {
      status: res.status,
      headers: responseHeaders,
    });
  } catch (error) {
    if (error instanceof BackendProxyBodyLimitError) {
      return NextResponse.json({ detail: error.message }, { status: 413 });
    }
    if (cancellableRead && request.signal.aborted) return new NextResponse(null, { status: 499 });
    console.error("[api/proxy]", method, path, error);
    return NextResponse.json(
      { message: "Error de conexión con el servidor" },
      { status: 502 }
    );
  }
}
