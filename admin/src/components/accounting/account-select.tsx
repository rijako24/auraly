"use client";

import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { PagedEntitySelect } from "@/components/forms/paged-entity-select";
import { accountingApi, type AccountingAccount } from "@/services/api/accounting";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { useBusinessContextStore } from "@/stores/business-context-store";

export function AccountSelect({ value, accounts, onChange, expenseOnly = false, liabilityOnly = false, assetOnly = false, clearable = false, paymentType, paymentBankId, category, financialFunction, disabled = false, resolveMissing = true, ariaLabel = "Seleccionar cuenta contable" }: {
  value: string;
  accounts?: Array<{ accountId: string; code: string; name: string }>;
  onChange: (value: string, account?: AccountingAccount) => void;
  expenseOnly?: boolean;
  liabilityOnly?: boolean;
  assetOnly?: boolean;
  clearable?: boolean;
  paymentType?: string;
  paymentBankId?: string;
  category?: string;
  financialFunction?: string;
  disabled?: boolean;
  resolveMissing?: boolean;
  ariaLabel?: string;
}) {
  const tenantId = useTenantContextStore(state => state.selectedTenantId);
  const businessId = useBusinessContextStore(state => state.selectedBusinessId);
  const [picked, setPicked] = useState<{ accountId: string; code: string; name: string } | null>(null);
  const selected = accounts?.find(account => account.accountId === value) ?? (picked?.accountId === value ? picked : null);
  const resolved = useQuery({
    queryKey: ["account-option", tenantId, businessId, value, expenseOnly, liabilityOnly, assetOnly],
    queryFn: () => accountingApi.accountOptions({ page: 1, pageSize: 1, accountId: value, expenseOnly, liabilityOnly, assetOnly }),
    // Prepared grids own their batch metadata, including unavailable accounts.
    enabled: resolveMissing && !!tenantId && !!value && !selected,
    staleTime: 5 * 60 * 1000,
  });
  const current = selected ?? (resolveMissing ? resolved.data?.items[0] : undefined);
  return <PagedEntitySelect<AccountingAccount>
    queryKey={["account-options", tenantId, businessId, expenseOnly, liabilityOnly, assetOnly, paymentType, paymentBankId, category, financialFunction]}
    value={value}
    onChange={(id, option, account) => { if (account) setPicked(account); onChange(id, account); }}
    loadPage={(search, page, pageSize) => accountingApi.accountOptions({ search, page, pageSize, expenseOnly, liabilityOnly, assetOnly, paymentType, paymentBankId, category, financialFunction })}
    getOption={account => ({ value: account.accountId, label: `${account.code} · ${account.name}` })}
    selectedOption={current ? { value: current.accountId, label: current.code ? `${current.code} · ${current.name}` : current.name } : null}
    placeholder="Seleccionar cuenta"
    searchPlaceholder="Buscar por código o nombre…"
    emptyMessage={category || financialFunction ? "No hay auxiliares compatibles. Revisa su función en el PUC." : undefined}
    ariaLabel={ariaLabel}
    onClear={clearable && value ? () => onChange("") : undefined}
    openOnTyping
    disabled={!tenantId || disabled}
  />;
}
