import { notFound } from "next/navigation";
import { PublicRestaurantMenu } from "@/components/restaurant/public-restaurant-menu";
import { readRestaurantMenuCode } from "@/lib/restaurant-links";

export default async function OrdersMenuPage({ params, searchParams }: {
  params: Promise<{ code: string }>;
  searchParams: Promise<{ s?: string | string[] }>;
}) {
  const [{ code: compactCode }, { s }] = await Promise.all([params, searchParams]);
  const code = readRestaurantMenuCode(compactCode);
  if (!code) notFound();
  const access = s === "1" ? "orders" : "choose-order-site";
  return <PublicRestaurantMenu key={`${code}-${access}`} code={code} access={access} />;
}
