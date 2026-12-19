import type { Metadata, Viewport } from "next";

export const metadata: Metadata = {
  title: "Auraly",
  description: "Punto de venta de Auraly",
  manifest: "/pos.webmanifest",
  icons: {
    icon: "/brand/auraly-app-icon.png",
    apple: "/brand/auraly-app-icon.png",
  },
};

export const viewport: Viewport = {
  themeColor: "#f8fafc",
  width: "device-width",
  initialScale: 1,
};

export default function PosLayout({ children }: { children: React.ReactNode }) {
  return children;
}
