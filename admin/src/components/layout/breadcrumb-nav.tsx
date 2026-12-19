"use client";

import * as React from "react";
import Link from "next/link";
import { usePathname } from "next/navigation";
import { navigation, type NavItem } from "./sidebar-nav-config";

import {
  Breadcrumb,
  BreadcrumbItem,
  BreadcrumbLink,
  BreadcrumbList,
  BreadcrumbPage,
  BreadcrumbSeparator,
} from "@/components/ui/breadcrumb";
const pathLabels: Record<string, string> = {
  invoices: "Facturas",
  dashboard: "Resumen comercial",
  analytics: "Analítica de ventas",
  reports: "Reportes",
  sales: "Ventas",
  impact: "Impacto comercial",
  "supplier-impact": "Proveedores: compras y ventas",
  products: "Productos",
  services: "Servicios",
  employees: "Empleados",
  reservations: "Reservaciones",
  calendar: "Calendario",
  conversations: "Conversaciones",
  leads: "Leads",
  payments: "Pagos",
  accounting: "Contabilidad",
  withholdings: "Retenciones",
  payroll: "Nómina",
  "financial-traceability": "Trazabilidad financiera",
  purchasing: "Compras",
  "goods-receipts": "Recepciones de compra",
  "purchase-returns": "Devoluciones a proveedor",
  "sales-debit-notes": "Notas débito de venta",
  "sales-returns": "Devoluciones de venta",
  "service-invoices": "Facturas de servicios",
  "invoice-charges": "Cargos de facturación",
  tenants: "Empresas",
  businesses: "Sedes",
  users: "Usuarios",
  roles: "Roles",
  "audit-logs": "Auditoría",
  settings: "Configuración",
  restaurant: "Restaurante",
  profile: "Perfil",
};

function getLabel(segment: string, href: string): string {
  const menu = navigation.find((entry): entry is NavItem => "href" in entry && entry.href === href);
  return pathLabels[segment] ?? menu?.name ?? segment.charAt(0).toUpperCase() + segment.slice(1);
}

interface BreadcrumbNavProps {
  className?: string;
}

export function BreadcrumbNav({ className }: BreadcrumbNavProps) {
  const pathname = usePathname();
  const segments = pathname.split("/").filter(Boolean);

  if (segments.length === 0) {
    return (
      <Breadcrumb className={className}>
        <BreadcrumbList>
          <BreadcrumbItem>
            <BreadcrumbPage>Resumen comercial</BreadcrumbPage>
          </BreadcrumbItem>
        </BreadcrumbList>
      </Breadcrumb>
    );
  }

  return (
    <Breadcrumb className={className}>
      <BreadcrumbList>
        {segments.map((segment, index) => {
          const href = "/" + segments.slice(0, index + 1).join("/");
          const label = href==="/dashboard/reports/products"?"Productos y rentabilidad":getLabel(segment,href);
          const isLast = index === segments.length - 1;

          return (
            <React.Fragment key={href}>
              {index > 0 && <BreadcrumbSeparator />}
              <BreadcrumbItem>
                {isLast ? (
                  <BreadcrumbPage>{label}</BreadcrumbPage>
                ) : (
                  <BreadcrumbLink asChild>
                    <Link href={href}>{label}</Link>
                  </BreadcrumbLink>
                )}
              </BreadcrumbItem>
            </React.Fragment>
          );
        })}
      </BreadcrumbList>
    </Breadcrumb>
  );
}
