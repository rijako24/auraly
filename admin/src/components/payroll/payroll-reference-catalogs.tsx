"use client";

import { useState } from "react";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import type { PayrollOptions } from "@/services/api/payroll";

const catalogLabels: Record<string, string> = {
  "payroll-accounting-category": "Categorías contables",
  "payroll-bank": "Bancos",
  "payroll-bank-account-type": "Tipos de cuenta bancaria",
  "payroll-calculation-method": "Métodos de cálculo",
  "payroll-concept-nature": "Naturalezas de concepto",
  "payroll-concept-treatment": "Tratamientos de concepto",
  "payroll-contract-type": "Tipos de contrato",
  "payroll-deduction-authority": "Autoridades de descuento",
  "payroll-dian-concept": "Conceptos DIAN",
  "payroll-identification-type": "Tipos de identificación",
  "payroll-novelty-type": "Tipos de novedad",
  "payroll-pay-frequency": "Periodicidades de pago",
  "payroll-payment-method": "Medios de pago",
  "payroll-risk-class": "Clases de riesgo",
  "payroll-rule-parameter": "Parámetros de cálculo",
  "payroll-run-kind": "Tipos de liquidación",
  "payroll-salary-type": "Tipos de salario",
  "payroll-system-concept-role": "Funciones de los conceptos",
  "payroll-worker-subtype": "Subtipos de trabajador",
  "payroll-worker-type": "Tipos de trabajador",
  "payroll-workflow-status": "Estados de nómina",
};

export function PayrollReferenceCatalogs({ catalogs }: { catalogs: PayrollOptions["catalogs"] }) {
  const [selected, setSelected] = useState("");
  const groups = Object.keys(catalogs).map(code => ({
    code, label: catalogLabels[code] ?? code,
  })).sort((a, b) => a.label.localeCompare(b.label, "es"));
  const active = groups.find(group => group.code === selected) ?? groups[0];
  const options = active ? catalogs[active.code] : [];
  return <Card className="min-w-0 rounded-3xl" role="region" aria-label="Catálogos de referencia">
    <CardHeader>
      <CardTitle>Catálogos de referencia</CardTitle>
      <CardDescription>Consulta las opciones que usan los contratos, las liquidaciones y la nómina electrónica.</CardDescription>
    </CardHeader>
    <CardContent className="space-y-4">
      {active && <Select value={active.code} onValueChange={setSelected}>
        <SelectTrigger aria-label="Catálogo de referencia" className="w-full sm:max-w-sm"><SelectValue /></SelectTrigger>
        <SelectContent>{groups.map(group => <SelectItem key={group.code} value={group.code}>{group.label}</SelectItem>)}</SelectContent>
      </Select>}
      {options.length ? <div className="overflow-x-auto rounded-xl border">
        <table className="w-full text-left text-sm">
          <thead className="bg-muted/60"><tr><th scope="col" className="p-3">Nombre</th><th scope="col" className="p-3">Código</th></tr></thead>
          <tbody className="divide-y">{options.map(option => <tr key={option.optionId}>
            <td className="p-3"><strong>{option.label}</strong>{option.description && <p className="text-muted-foreground">{option.description}</p>}</td>
            <td className="break-all p-3 text-muted-foreground">{option.dianCode ?? option.code}</td>
          </tr>)}</tbody>
        </table>
      </div> : <p className="text-sm text-muted-foreground">Este catálogo no tiene opciones disponibles.</p>}
    </CardContent>
  </Card>;
}
