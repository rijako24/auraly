"use client";

import { useState } from "react";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { ArrowLeft } from "lucide-react";
import { toast } from "sonner";

import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PageError } from "@/components/ui/page-error";
import { PageLoading } from "@/components/ui/page-loading";
import { canCreateSelectedAccess, UserAccessFields } from "@/components/users/user-access-fields";
import { userRoleAssignments } from "@/lib/party-user-role-selection";
import { useUserAccessRoleOptions } from "@/hooks/use-roles";
import { usersApi } from "@/services/api";

export default function NewUserPage() {
  const router = useRouter();
  const searchParams = useSearchParams();
  const partyId = searchParams.get("partyId") ?? undefined;
  const requestedReturnTo = searchParams.get("returnTo");
  const returnTo = requestedReturnTo?.startsWith("/dashboard/")
    ? requestedReturnTo
    : "/dashboard/parties";
  const partyNameParts = (searchParams.get("name")?.trim() ?? "").split(/\s+/).filter(Boolean);
  const firstName = partyNameParts.shift() ?? "";
  const { data: roles = [], isLoading, isError, refetch } = useUserAccessRoleOptions(undefined);
  const [form, setForm] = useState({
    firstName,
    lastName: partyNameParts.join(" "),
    email: searchParams.get("email") ?? "",
    username: "",
    password: "",
    phoneNumber: searchParams.get("phone") ?? "",
    partyId,
  });
  const [selectedRoles, setSelectedRoles] = useState<Set<string>>(new Set());
  const [siteIds, setSiteIds] = useState<Set<string>>(new Set());
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [errors, setErrors] = useState<Record<string, string>>({});

  const updateForm = (key: keyof typeof form, value: string) =>
    setForm((prev) => ({ ...prev, [key]: value }));

  const handleSubmit = async (event: React.FormEvent) => {
    event.preventDefault();
    const nextErrors: Record<string, string> = {};
    if (!form.firstName.trim()) nextErrors.firstName = "Este campo es requerido";
    if (!form.lastName.trim()) nextErrors.lastName = "Este campo es requerido";
    if (!form.email.trim()) nextErrors.email = "Este campo es requerido";
    if (!form.username.trim()) nextErrors.username = "Este campo es requerido";
    if (!form.password.trim()) nextErrors.password = "Este campo es requerido";
    if (selectedRoles.size === 0 || siteIds.size === 0) nextErrors.roles = "Selecciona al menos un rol y una sede.";
    else if (!canCreateSelectedAccess(roles, selectedRoles, siteIds)) nextErrors.roles = "Revisa las sedes autorizadas para los roles seleccionados.";
    setErrors(nextErrors);
    if (Object.keys(nextErrors).length > 0) return;
    setIsSubmitting(true);
    try {
      await usersApi.create({
        ...form,
        phoneNumber: form.phoneNumber.trim() || null,
        roles: userRoleAssignments(selectedRoles, siteIds),
      });
      toast.success("Usuario creado");
      router.push(returnTo);
    } catch (error) {
      toast.error(error instanceof Error ? error.message : "No se pudo crear el usuario");
    } finally {
      setIsSubmitting(false);
    }
  };

  if (isLoading) return <PageLoading cards={1} />;
  if (isError) return <PageError onRetry={refetch} />;

  return (
    <div className="space-y-6">
      <div className="flex items-center gap-4">
        <Button variant="ghost" size="icon" asChild>
          <Link href={returnTo}><ArrowLeft className="h-4 w-4" /></Link>
        </Button>
        <div className="flex-1">
          <h1 className="text-2xl font-semibold tracking-tight">Nuevo Usuario</h1>
          <p className="text-muted-foreground">Crea un nuevo usuario en la plataforma</p>
        </div>
      </div>

      <form onSubmit={handleSubmit} className="space-y-6">
        <Card>
          <CardHeader><CardTitle>Datos del usuario</CardTitle></CardHeader>
          <CardContent className="space-y-4">
            <div className="grid gap-4 sm:grid-cols-2">
              <UserField id="firstName" label="Nombre" error={errors.firstName}><Input id="firstName" aria-invalid={Boolean(errors.firstName)} className={errors.firstName ? "border-destructive" : ""} value={form.firstName} onChange={(e) => updateForm("firstName", e.target.value)} /></UserField>
              <UserField id="lastName" label="Apellido" error={errors.lastName}><Input id="lastName" aria-invalid={Boolean(errors.lastName)} className={errors.lastName ? "border-destructive" : ""} value={form.lastName} onChange={(e) => updateForm("lastName", e.target.value)} /></UserField>
            </div>
            <UserField id="email" label="Correo" error={errors.email}><Input id="email" type="email" aria-invalid={Boolean(errors.email)} className={errors.email ? "border-destructive" : ""} value={form.email} onChange={(e) => updateForm("email", e.target.value)} /></UserField>
            <UserField id="username" label="Usuario" error={errors.username}><Input id="username" aria-invalid={Boolean(errors.username)} className={errors.username ? "border-destructive" : ""} value={form.username} onChange={(e) => updateForm("username", e.target.value)} /></UserField>
            <UserField id="password" label="Contraseña de acceso y modo sin conexión POS" error={errors.password}><Input id="password" type="password" aria-invalid={Boolean(errors.password)} className={errors.password ? "border-destructive" : ""} value={form.password} onChange={(e) => updateForm("password", e.target.value)} /></UserField>
            <div className="space-y-2"><Label htmlFor="phoneNumber">Telefono</Label><Input id="phoneNumber" value={form.phoneNumber} onChange={(e) => updateForm("phoneNumber", e.target.value)} /></div>
          </CardContent>
        </Card>

        <Card>
          <CardHeader><CardTitle>Acceso del usuario</CardTitle></CardHeader>
          <CardContent>
            <UserAccessFields roles={roles} roleIds={selectedRoles} siteIds={siteIds}
              onRolesChange={setSelectedRoles} onSitesChange={setSiteIds} error={errors.roles} />
          </CardContent>
        </Card>

        <div className="flex gap-2">
          <Button type="submit" disabled={isSubmitting}>{isSubmitting ? "Creando..." : "Crear Usuario"}</Button>
          <Button variant="outline" asChild><Link href={returnTo}>Cancelar</Link></Button>
        </div>
      </form>
    </div>
  );
}

function UserField({ id, label, error, children }: { id: string; label: string; error?: string; children: React.ReactNode }) {
  return (
    <div className="space-y-2">
      <Label htmlFor={id}>{label} <span aria-hidden className="text-destructive">*</span></Label>
      {children}
      {error && <p className="text-sm text-destructive">{error}</p>}
    </div>
  );
}
