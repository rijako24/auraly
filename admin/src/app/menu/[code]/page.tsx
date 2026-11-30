import { PublicRestaurantMenu } from "@/components/restaurant/public-restaurant-menu";

export default async function RestaurantMenuPage({ params, searchParams }: {
  params: Promise<{ code: string }>;
  searchParams: Promise<{ elegirSede?: string | string[]; pedidos?: string | string[] }>;
}) {
  const [{ code }, { elegirSede, pedidos }] = await Promise.all([params, searchParams]);
  const chooseSite = elegirSede === "1";
  const access = chooseSite ? "choose-order-site" : pedidos === "1" ? "orders" : "menu";
  return <PublicRestaurantMenu key={`${code}-${access}`} code={code} access={access} />;
}
