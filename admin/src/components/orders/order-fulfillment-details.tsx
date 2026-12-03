export const restaurantOrderModeLabels = { Delivery: "Domicilio", Pickup: "Recogida" } as const;

export function OrderFulfillmentDetails({ name, phone, address }: {
  name?: string | null;
  phone?: string | null;
  address?: string | null;
}) {
  if (!name && !phone && !address) return null;

  const dialNumber = phone?.replace(/[^+\d]/g, "");

  return (
    <dl aria-label="Datos de entrega" className="grid grid-cols-2 gap-x-4 gap-y-2 rounded-xl border bg-background/75 px-3 py-2.5 text-sm text-foreground">
      {name && <div className="min-w-0">
        <dt className="text-xs font-medium text-muted-foreground">Nombre</dt>
        <dd className="break-words font-semibold">{name}</dd>
      </div>}
      {phone && <div className="min-w-0">
        <dt className="text-xs font-medium text-muted-foreground">Teléfono</dt>
        <dd className="break-words font-semibold tabular-nums">
          {dialNumber && /\d/.test(dialNumber) ? <a className="text-primary hover:underline" href={`tel:${dialNumber}`}>{phone}</a> : phone}
        </dd>
      </div>}
      {address && <div className="col-span-full min-w-0">
        <dt className="text-xs font-medium text-muted-foreground">Dirección</dt>
        <dd className="break-words">{address}</dd>
      </div>}
    </dl>
  );
}
