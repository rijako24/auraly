# Decisión definitiva: maestro de personas, roles, sedes y cuentas de usuario

**Estado:** Aceptada
**Fecha:** 29 de julio de 2026
**Ámbito:** Auraly Commerce, SaaS y On-Premise

**Vigencia del alcance de maestros:** las definiciones históricas de roles por `BusinessId`, sus estructuras y criterios de migración de este documento fueron reemplazados por [maestros comerciales del tenant](implementation/tenant-owned-commerce-masters.md). Para Mesero rige el [diseño gastronómico revisado](implementation/restaurant-pos-design.md#5-meseros-autorización-y-equipos): rol compartido por tenant, sin habilitación comercial adicional por sede. La separación Party/Usuario y la prohibición de crear usuarios automáticamente siguen vigentes.

## 1. Decisión

Auraly tendrá un único maestro canónico `Party` para representar una persona natural o una organización.

Cliente, proveedor, empleado, vendedor, transportador, conductor y usuario no serán copias de la persona ni clases persistidas mediante herencia. Serán relaciones especializadas que referencian la misma `Party`.

```text
Party
 ├── Customer
 ├── Supplier
 ├── Employee
 ├── Seller
 ├── Carrier
 ├── Driver
 └── UserAccount (opcional)
```

La fila especializada es la fuente de verdad del rol. No se crearán booleanos `IsCustomer`, `IsSupplier`, `IsEmployee` o `IsUser` en `Parties`.

Una misma Party puede combinar roles, pero un rol no concede otro automáticamente: un cliente puede ser proveedor; un empleado puede ser vendedor y usuario; un proveedor no obtiene acceso; un usuario puede no ser empleado.

### Extensión gastronómica diseñada

El rol especializado Mesero y su configuración se incorporarán conforme al
[diseño de restaurante](implementation/restaurant-pos-design.md#5-meseros-autorización-y-equipos).
Mantiene esta composición de Party y roles independientes. Su alcance y vínculo
manual de Usuario se definen allí; esta nota no declara implementado el rol.

## 2. Conocimiento absorbido de Xion

Se conserva el principio útil de Xion: `Persona` concentra información común y cada capacidad posee tabla específica.

No se copian IDs numéricos, flags `EsCliente`/`EsProveedor`, contraseñas, teléfonos repetidos, dirección única, identificación usada para distinguir sedes, personas duplicadas para representar establecimientos ni un grafo Entity Framework compartido por todos los módulos.

Auraly usa composición y contratos públicos, no herencia persistente.

## 3. Propiedad y aislamiento

`Parties` lleva `TenantId` porque una identidad puede relacionarse con varios `Business` del mismo tenant. Aquí no es redundante: Party no pertenece a un solo negocio. Nunca se comparte una Party entre tenants.

Las tablas hijas no repiten TenantId cuando se deriva por PartyId, excepto si una restricción SQL, partición o integridad demostrada lo necesita.

Los roles comerciales llevan `BusinessId`: Customers, Suppliers, Employees, Sellers y, cuando aplica, Carriers y Drivers. Su unicidad mínima es `PartyId + BusinessId` por rol.

## 4. Modelo SQL canónico

Todos los IDs internos son UUIDv7 generados por la aplicación.

### Parties

Campos mínimos:

- PartyId, TenantId y PartyKind (`NaturalPerson` u `Organization`);
- DisplayName;
- nombres/apellidos o razón social/nombre comercial/representante;
- país y tipo de identificación;
- identificación original y normalizada;
- dígito de verificación separado;
- datos personales opcionales solo con caso de uso;
- estado, auditoría y RowVersion.

La identificación primaria queda en Parties para imponer:

```text
UNIQUE (TenantId, IdentificationCountryCode, IdentificationTypeCode, NormalizedIdentification)
```

La normalización depende del tipo. Para NIT colombiano se eliminan solo separadores de presentación y el dígito va separado. Esa regla no se aplica ciegamente a pasaportes o documentos extranjeros.

### PartyIdentifications

Colección opcional para identificaciones adicionales. No duplica la primaria. Conserva país, tipo, original, normalizada, vigencia, estado y auditoría.

### PartyContacts

Colección con PartyContactId, PartyId, PartySiteId opcional, tipo, propósito, valor original/normalizado, principal, estado y auditoría. No existirán Phone1 a Phone4.

### PartyAddresses

Colección con PartyAddressId, PartyId, PartySiteId opcional, propósito, dirección, geografía, código postal, coordenadas opcionales, principal, estado y auditoría.

### PartyTaxResponsibilities

Responsabilidades fiscales vigentes. El catálogo canónico de códigos se aprovisiona en
`reference.Options` bajo `tax-responsibility`; el perfil tributario del tercero conserva
la selección vigente en `CounterpartyWithholdingProfiles.Responsibilities`. Las reglas
de retención no se asignan manualmente al tercero: el motor las resuelve por dirección,
concepto, jurisdicción, base y responsabilidades requeridas. Los documentos conservan
snapshot y no dependen del valor actual.

El catálogo se consulta y administra desde Contabilidad → Retenciones →
Responsabilidades tributarias. La creación exige `catalog.update` y se realiza en el
maestro, no dentro del formulario de una regla. Una regla exige que el tercero tenga
todas las responsabilidades seleccionadas; sin selección, no filtra por esta dimensión.

### PartySites

Representa sedes o establecimientos:

- PartySiteId y PartyId;
- código corto, nombre y nombre comercial opcional;
- dirección y contactos;
- IsPrimary, IsBillingSite, IsDeliverySite;
- estado y auditoría.

El código es único por Party y solo puede existir una sede principal activa. Una sede no crea otra identidad ni repite el documento. Si tiene identificación legal distinta, es otra Party.

Para el documento soporte de un proveedor residente, `SellerPostalZone` se toma
exclusivamente de `PartySites.PostalCode` de su sede principal activa y se
congela en el snapshot fiscal. La dirección fiscal del emisor pertenece a la
configuración fiscal del negocio y no sustituye la del proveedor. El catálogo
de ciudades no contiene código postal: una ciudad puede tener varios, por lo
que no se infiere uno a partir de `CityId`. Si faltan la sede principal o su
código postal de seis dígitos, la emisión se detiene con un error específico.

Ejemplo POS:

```text
900123456-7 · Comercial ABC · NORTE · Bucaramanga
900123456-7 · Comercial ABC · CENTRO · Floridablanca
```

### Customers

CustomerId, PartyId, BusinessId, código opcional, alta, estado, vendedor predeterminado, condiciones comerciales mínimas, auditoría y RowVersion. Restricción `UNIQUE (PartyId, BusinessId)`.

CxC pertenece a Receivables y referencia CustomerId.

### CustomerPricingSettings

CustomerId, BusinessId solo si hace falta para integridad SQL, PriceListId o PriceChannelId (nunca ambos), vigencia y auditoría.

Sin lista ni canal se usa el precio base del producto para el Business. La ausencia de precio especial nunca bloquea. La configuración pertenece al cliente, no a la sede.

### Suppliers

SupplierId, PartyId, BusinessId, código/EAN, crédito, reglas de recepción, tipos de suministro confirmados, contacto, estado y auditoría. Restricción `UNIQUE (PartyId, BusinessId)`.

Productos, costos y CxP referencian SupplierId.

### Employees

EmployeeId, PartyId, BusinessId, código, cargo, ingreso/retiro, sede, estado y auditoría. No contiene credenciales y puede existir sin usuario.

### Sellers

SellerId, PartyId, BusinessId, código, alta, estado, sedes permitidas y auditoría. Puede ser empleado o contratista, con o sin usuario. Ventas y pedidos referencian SellerId.

### Carriers y Drivers

Carrier es la persona u organización responsable del transporte. Driver es la persona natural que conduce. Se separan porque una transportadora puede tener varios conductores. El MVP no implementa TMS.

### AppUsers

Una cuenta de usuario es identidad de autenticación, no rol comercial. Conserva UserId, TenantId, PartyId opcional, usuario/correo de acceso normalizados, proveedor de identidad o hash seguro, estado, bloqueo, expiración y auditoría.

La pestaña Usuario de la ficha del tercero muestra el nombre de acceso. Con `users.update` se puede editar al guardar el tercero mediante el comando de actualización de usuarios existente; Parties no escribe credenciales. El nombre se normaliza y debe ser único dentro del tenant, sin cambiar UserId, PartyId, roles, contraseña ni documentos históricos. La sincronización de seguridad existente lleva el nuevo nombre al POS; una caja desconectada lo recibe al sincronizar. Los clientes anteriores que omiten el nombre en la actualización mantienen el valor actual. No se requiere migración de datos.

PartyId puede ser nulo para cuentas técnicas. Ser cliente, proveedor, empleado o vendedor no concede acceso. Permisos se asignan a UserId. No se migran contraseñas. Correo de acceso y correo fiscal pueden diferir.

**Acceso del usuario.** Usuarios y la pestaña Usuario del tercero usan el mismo selector de roles y sedes. Al crear la cuenta se registra cada combinación de rol y sede seleccionada. Las sedes vienen del contexto de ejecución del administrador. Un administrador con acceso a toda la organización ve sus sedes activas. Un usuario con acceso a sedes específicas ve las que tiene asignadas.

Al editar una cuenta, cada pestaña muestra las sedes del rol que se está editando. La marca «Asignado» identifica los roles que tienen al menos una asignación en el formulario. Cambiar de pestaña conserva la selección de los demás roles.

El editor marca los roles con permisos de plataforma y habilita cada sede según las operaciones que Identidad permite a la cuenta que está editando. La consulta trae el catálogo y los alcances permitidos en una sola petición. Usa la misma regla que comprueba el guardado, que vuelve a validar los permisos vigentes. Si el acceso cambia durante la edición, la ficha muestra el motivo que devuelve Identidad.

Identidad valida cada asignación en `UserRoles` con el rol, la organización, la sede y los permisos de quien hace el cambio. La asignación y la revocación de varios accesos se guardan en una sola transacción, con la sincronización de seguridad existente. Las asignaciones antiguas con alcance de toda la organización conservan su vigencia hasta que un administrador autorizado las retire.

«Guardar tercero» ejecuta la operación de identidad del tercero y los comandos aplicables a sus fichas de rol. Esas operaciones pueden confirmarse por separado. Si un comando posterior falla, la ficha vuelve a leer los datos guardados para reconciliar el estado.

## 5. Composición, no herencia

No se usará table-per-hierarchy, table-per-type, un grafo EF común ni una tabla PartyRoles que duplique las tablas especializadas.

```text
Customers.PartyId -> Parties.PartyId
Suppliers.PartyId -> Parties.PartyId
Employees.PartyId -> Parties.PartyId
Sellers.PartyId   -> Parties.PartyId
AppUsers.PartyId  -> Parties.PartyId
```

Una vista puede proyectar roles efectivos, pero la fila especializada es la única fuente de verdad.

## 6. Propiedad modular

- Parties: identidad, normalización, identificaciones, contactos, direcciones, sedes y fiscalidad.
- Sales: Customers, condiciones comerciales, selección de sede y snapshot del adquirente.
- Purchasing: Suppliers, condiciones, producto-proveedor y costos.
- Workforce/Organization: Employees, Sellers, Carriers, Drivers y asignaciones.
- Authorization: AppUsers, credenciales, sesiones, perfiles, permisos y alcances.

Una base compartida no autoriza consultas directas a tablas internas de otro módulo.

## 7. Creación administrativa y POS

La web normaliza y busca primero. Si Party existe, muestra roles y sedes y agrega solo el rol necesario. Agregar sede nunca crea otra Party ni concede usuario.

La ficha tiene pestañas de información general, identificaciones, contactos, sedes, fiscal y roles. Cada pestaña consume el contrato de su módulo dueño.

El listado de terceros conserva un único propietario de carga y una sola consulta SQL por página. La búsqueda exige todas las palabras, aunque coincidan en campos distintos (nombre, identificación o contactos activos); no cambia esa regla para ganar velocidad. La consulta calcula elegibilidad por rol y coincidencias por conjunto, cuenta las identidades filtradas y aplica orden y límite antes de cargar sus datos. Sus tablas temporales solo contienen claves/términos de la petición: no son nuevos maestros ni proyecciones persistidas. El enriquecimiento y las respuestas de las mutaciones comparten la misma proyección y las relaciones uno a uno respaldadas por las claves únicas de los roles.

El POS:

1. busca identificación normalizada;
2. devuelve Party, Customer del negocio y sedes;
3. si Party existe sin Customer, agrega el rol con permiso;
4. si no existe, crea `Party + Customer + PartySite principal` atómicamente;
5. exige selección si hay varias sedes;
6. devuelve PartyId, CustomerId y PartySiteId;
7. regresa al campo de captura.

Web y POS usan los mismos comandos de aplicación; cambian autenticación, permisos y riqueza del contrato.

## 8. Creación offline

POS Edge persiste en SQLite un cliente pendiente con UUIDv7, identificación original/normalizada, datos fiscales, sede, idempotency key y estado.

Al reconectar, el servidor crea o reutiliza Party, Customer y sede, devuelve IDs canónicos y no modifica la factura ni su snapshot. Colisiones concurrentes se resuelven reconsultando la restricción única. Un cliente nuevo offline usa precio base.

## 9. Snapshot documental

Factura, pedido, compra, devolución, entrada y cartera conservan IDs, identificación, nombre/razón social, nombre comercial, sede, dirección, ubicación, contacto requerido, responsabilidades fiscales y condición comercial pertinente.

Cambiar Party, sede, rol o usuario no cambia documentos históricos.

## 10. Evolución de Auraly actual

No habrá maestros paralelos:

- CommerceCustomers se migra a Parties + Customers; puede conservarse CustomerId como ID del rol.
- CustomerBusinessPricing se convierte en CustomerPricingSettings.
- CommerceSellers se migra a Parties + Sellers, preservando SellerId cuando sea seguro.
- Employees se migra a Parties + Employees; Name deja de ser otra fuente de verdad.
- AppUsers recibe PartyId opcional; no se fusiona solo por nombre o correo.
- ExternalCommerceCustomers permanece como mapa de integración enlazado al Party/Customer canónico; no es otro maestro.

## 11. Migración desde Xion

1. Extraer Personas y tablas especializadas.
2. Normalizar por país/tipo.
3. detectar coincidencias seguras, posibles, conflictos e inválidas.
4. Crear una Party por coincidencia segura.
5. Crear todos sus roles.
6. Convertir PersonaSucursal en PartySites.
7. Convertir configuraciones por empresa/sucursal en configuraciones por Business.
8. Crear LegacyEntityMap.
9. Conciliar cantidades y referencias.

No se fusiona automáticamente si difieren tipo/país, los nombres contradicen la identidad, el documento es vacío/genérico o la relación de sede es inconsistente. Se genera informe de intervención. Las tablas especializadas prevalecen sobre flags contradictorios. Las contraseñas no se migran.

## 12. Restricciones y permisos

Restricciones mínimas:

- identidad única por tenant, país y tipo;
- Customer/Supplier/Employee/Seller únicos por Party y Business;
- código de sede único y una sede principal;
- lista/canal excluyentes;
- creación rápida idempotente y concurrente sin duplicados;
- ninguna referencia cruza negocios indebidamente.

Permisos mínimos:

- parties.read/create/update;
- parties.identifications/contacts/sites.manage;
- customers.read/create/update y customers.pricing.manage;
- suppliers.read/manage;
- employees/sellers/carriers/drivers.manage;
- security.users.manage;
- pos.customer.create y pos.customer.site.create.

La API siempre revalida permiso y alcance.

## 13. Pruebas obligatorias

- formatos equivalentes de NIT producen una Party;
- tipos documentales y tenants no se mezclan;
- alta concurrente produce una Party;
- conflictos no se fusionan silenciosamente;
- Party puede ser Customer y Supplier;
- agregar/desactivar un rol no altera otros;
- Supplier no obtiene UserAccount;
- varias sedes comparten identidad y agregar sede no crea Party;
- Party puede ser Customer de varios Businesses con condiciones independientes;
- lista/canal de otro Business se rechaza y sin ambos se usa precio base;
- creación offline sobrevive reinicio y dos cajas convergen en una Party;
- snapshot fiscal permanece inmutable;
- permisos se validan en API;
- migración concilia conteos/referencias y reporta conflictos;
- no quedan maestros paralelos;
- DACPAC compila, despliega y SQL Server real valida restricciones/concurrencia.

## 14. Orden de implementación

Esta decisión se implementa en rebanada propia:

1. Parties y normalización.
2. Evolución de clientes y precios.
3. Sedes y contactos.
4. Administración y creación rápida POS.
5. Sincronización offline.
6. Proveedores.
7. Empleados y vendedores.
8. Transportadores y conductores.
9. Asociación opcional de AppUsers.
10. Migración y conciliación Xion.

No se declara terminada una etapa con tablas o contratos aislados. Requiere consumidor, API autorizada, interfaz, SQL Server, pruebas y evidencia.

## 15. Decisión final

Se conserva lo mejor de Xion —una identidad común con múltiples capacidades— y se mejora con composición, roles especializados como única fuente de verdad, usuario separado, identidad normalizada, sedes hijas, configuración por negocio, snapshots inmutables y límites modulares.

CommerceCustomers, CommerceSellers, Employees y los datos personales duplicados en AppUsers evolucionarán hacia este modelo sin compatibilidad legacy permanente.
