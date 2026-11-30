export function buildLoginRedirect(pathname: string, search = ""): string {
  return `/login?redirect=${encodeURIComponent(localRedirectPath(`${pathname || "/"}${search}`, "/"))}`;
}

export function localRedirectPath(target: string, fallback: string): string {
  return target.startsWith("/") && !target.startsWith("//") && !target.startsWith("/\\") ? target : fallback;
}
