"use client";

import { useEffect, useState } from "react";
import { usePathname } from "next/navigation";
import { AuralyLoadingState } from "@/components/brand/auraly-loading-state";
import { isPublicRestaurantPath } from "@/lib/restaurant-links";

export function AppBootScreen() {
  const pathname = usePathname();
  const [visible, setVisible] = useState(true);

  useEffect(() => {
    const minimumDisplay = window.setTimeout(() => setVisible(false), 900);
    return () => window.clearTimeout(minimumDisplay);
  }, []);

  if (!visible || (pathname && isPublicRestaurantPath(pathname))) return null;
  return <AuralyLoadingState title="Iniciando Auraly" overlay />;
}
