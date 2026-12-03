import { notFound } from "next/navigation";
import { PublicRestaurantMenu } from "@/components/restaurant/public-restaurant-menu";
import { readRestaurantMenuCode } from "@/lib/restaurant-links";

export default async function MenuPage({ params }: { params: Promise<{ code: string }> }) {
  const code = readRestaurantMenuCode((await params).code);
  if (!code) notFound();
  return <PublicRestaurantMenu key={code} code={code} />;
}
