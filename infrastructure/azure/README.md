# Despliegue de Auraly en Azure

Esta es la guía canónica para aprovisionar y desplegar Auraly. Todos los comandos se ejecutan desde la raíz de `main`; no se debe publicar desde una rama experimental ni desde el worktree de `feature/gpt-5-mini`.

Los despliegues Bicep son incrementales. No eliminan recursos que no estén en la plantilla, pero cualquier cambio debe revisarse primero con `Validate` y `WhatIf`.

## Ambientes y recursos creados

| Componente | Compartido | DEV | PROD |
| --- | --- | --- | --- |
| Resource group | `RG-AURALY-SHARED` | `RG-AURALY-DEV` | `RG-AURALY-PROD` |
| Azure AI Foundry | `ai-auraly-shared-uo2w7msy` | Identidad con RBAC sobre el compartido | Identidad con RBAC sobre el compartido |
| Managed Identity | — | `id-auraly-dev` | `id-auraly-prod` |
| Communication Services / Email | — | `acs-auraly-dev-*` / `email-auraly-dev-*` | `acs-auraly-prod-*` / `email-auraly-prod-*` |
| App Configuration | — | `cfg-auraly-dev-w5usmo6w` | `cfg-auraly-prod-7sov4nxc` |
| Service Bus | — | `sb-auraly-dev-w5usmo6w` | `sb-auraly-prod-7sov4nxc` |
| Storage | — | `stauralydevw5usmo6w` | `stauralyprod7sov4nxc` |
| SQL Server / base | — | `sql-auraly-dev-w5usmo6w` / `auraly-dev` | `sql-auraly-prod-7sov4nxc` / `auraly-prod` |
| Function App | — | `func-auraly-dev-w5usmo6w` | `func-auraly-prod-7sov4nxc` |
| Web API | — | `api-auraly-dev-w5usmo6w` | `api-auraly-prod-7sov4nxc` |
| Admin Static Web App | — | `admin-auraly-dev-w5usmo6w` | `admin-auraly-prod-7sov4nxc` |
| Observabilidad | — | `appi-auraly-dev`, `log-auraly-dev` | `appi-auraly-prod`, `log-auraly-prod` |

Los nombres globales tienen un sufijo determinístico. Si cambia la suscripción, no se deben copiar los sufijos anteriores: se toman de las salidas del despliegue.

Política de costo:

- Azure SQL: Basic (5 DTU, 2 GB) en DEV y Standard S1 (20 DTU, hasta 250 GB) en PROD. En West US 2, S1 cuesta aproximadamente USD 0,9677/día (USD 29,44 por 30,42 días), antes de impuestos; validar el precio regional antes de promover infraestructura.
- Function App: Flex Consumption, sin instancias always-ready.
- Web API: F1 en DEV y B1 en PROD.
- Admin: Static Web Apps Free.
- App Configuration: Free y acceso con Managed Identity.
- Service Bus: Standard porque el motor usa sesiones.
- Storage: Standard LRS, claves compartidas y acceso público a blobs deshabilitados.
- Application Insights: límite de ingestión de 0,1 GB por día.

La plantilla crea Azure Communication Services y Email Services en ambos
ambientes. Solo PROD vincula el dominio propio verificado `mail.auralyapp.co`;
DEV no tiene dominio vinculado, remitente configurado ni entrega de correo
habilitada. Los dominios administrados por Azure se retiraron para conservar
un único dominio de envío. La paridad declarativa no sustituye la validación
posterior al despliegue: PROD debe confirmar que el dominio está vinculado y
que un correo de prueba llega antes de habilitar invitaciones o recuperación
de contraseña para clientes.

Azure AI Foundry existe una sola vez en `RG-AURALY-SHARED`. DEV y PROD consumen los despliegues `gpt-4.1-mini` y `whisper` mediante Managed Identity; no se crean cuentas ni llaves de OpenAI por ambiente.

### Línea base desplegada

La línea base DEV registrada es `0.1.0-rc7`, generada y desplegada por el pipeline desde el commit `4eaa18635f1096b4676387add233382276cf86c1` con árbol limpio. El workflow publicó base de datos, Function, Web API y Admin, validó sus health checks y archivó los artefactos bajo el tag `auraly-v0.1.0-rc7` en el contenedor privado. La Web API DEV usa F1 y debe comprobarse antes de asumir que está activa, porque el plan puede suspenderse por cuota diaria.

## Ruta canónica: pipeline de release

`Quality gates` admite ejecución manual con `integration_test_filter` para
comprobar un cambio puntual sobre la regresión previa documentada. Reutiliza
el mismo proyecto y entorno SQL, exige al menos un caso ejecutado y conserva
los límites de rendimiento. Esa ejecución sólo valida pruebas: no publica
artefactos ni despliega. Las ejecuciones automáticas conservan su alcance completo.

Los despliegues ordinarios ya no se ejecutan desde el equipo del operador. Se usa el workflow manual `.github/workflows/deploy-auraly-release.yml`:

Antes de publicar a DEV, aplicar la [política de regresión previa a DEV](../../docs/estandares-de-ingenieria.md#regresión-previa-a-dev-y-correcciones-posteriores): pruebas locales completas, regresión del conjunto y, si hay correcciones, verificación de los caminos afectados conservando la base. Agrupar los hallazgos antes de repetir un despliegue.

1. En GitHub Actions, abrir **Deploy Auraly release** y seleccionar **Run workflow**.
2. Para DEV, indicar una versión nueva, `ref=main` y el alcance auditado en `components`. Los valores permitidos son `database`, `function`, `api`, `admin` y `pos-installer`, separados por coma. Por defecto el pipeline ejecuta todas las pruebas. Para un ajuste acotado sobre una regresión previa revisada se pueden indicar `integration_test_filter` y `baseline_quality_run_id` juntos: sólo se ejecutan los casos seleccionados, deben ejecutar al menos una prueba y el manifiesto conserva filtro y base. La revisión debe demostrar que el filtro cubre todos los cambios y cualquier fallo pendiente de esa base; no se presenta una base con fallos como aprobada. Se compila y crea una sola vez el release completo, pero se despliegan únicamente los componentes declarados. Un despliegue de API sin `database` no modifica el esquema: antes de publicar compara el DACPAC del release con la base destino y se bloquea si falta una tabla, columna, procedimiento, vista, función, tipo o secuencia requerida por ese release.
3. El alcance queda guardado en `manifest.json` antes de archivar y etiquetar el release. Para PROD se elige la misma versión validada en DEV: el pipeline descarga los mismos bytes y reutiliza obligatoriamente ese alcance; no recompila, amplía ni reemplaza componentes ajenos al cambio.
4. Revisar el resumen final y los health checks. Un job fallido no se corrige con comandos aislados: se reejecuta el job idempotente después de corregir la causa.

Las migraciones revisadas previas al DACPAC pasan por
`Invoke-ReviewedPreDacpacMigration`. Ese ejecutor sustituye explícitamente
`$(DeploymentEnvironment)` por el destino validado y rechaza cualquier variable
SQLCMD sin resolver antes de ejecutar lotes. SQLPackage recibe el mismo destino
para sus scripts; no se presupone que expanda el SQL enviado previamente por
ADO. La regresión ejecuta la preparación real del publicador para DEV, PROD y
una variable desconocida, además de probar en SQL la migración idempotente de
centros y sus referencias históricas. No se cambia el plan aprobado ni se
renombran centros fuera de él. Si cambian los scripts de un release ya archivado,
se integra el arreglo y se genera otra versión; no se reemplazan sus bytes ni
se ejecuta una reparación manual para saltar el control.

Cada environment de GitHub (`dev` y `prod`) debe definir las variables `AZURE_CLIENT_ID`, `AZURE_TENANT_ID` y `AZURE_SUBSCRIPTION_ID`. DEV también define los secretos `AURALY_SIGNING_PFX_BASE64`, `AURALY_SIGNING_PFX_PASSWORD` y `AURALY_SIGNING_THUMBPRINT` del certificado Authenticode de publicación; el workflow rechaza el release si falta alguno o si el PFX no coincide con la huella esperada. La identidad usa federación OIDC y no guarda secretos de Azure. Además necesita `Contributor` en su resource group, `Storage Blob Data Contributor` en el storage del ambiente y un usuario contenido con permisos de despliegue en Azure SQL. La identidad PROD solo recibe `Storage Blob Data Reader` sobre el archivo privado de DEV para promover exactamente el release aprobado. `prod` debe tener aprobación obligatoria en GitHub Environments. Los tokens existentes `AZURE_STATIC_WEB_APPS_API_TOKEN_AURALY_DEV` y `AZURE_STATIC_WEB_APPS_API_TOKEN_AURALY_PROD` publican el Admin. Los binarios y el DACPAC no se publican como GitHub Release porque este repositorio es público.

El bootstrap se ejecuta una sola vez por ambiente desde una sesión administradora de Azure y GitHub. Requiere el módulo PowerShell `SqlServer` para crear el usuario contenido sin contraseña:

```powershell
Install-Module SqlServer -Scope CurrentUser
./infrastructure/azure/Initialize-AuralyGitHubOidc.ps1 -Environment dev
./infrastructure/azure/Initialize-AuralyGitHubOidc.ps1 -Environment prod
```

Después del bootstrap, configurar en GitHub la aprobación obligatoria del environment `prod`. El runtime de API/Function conserva su propia Managed Identity; la identidad `id-auraly-github-<ambiente>` solo puede autenticarse desde el environment correspondiente del repositorio y se usa exclusivamente para desplegar.

El pipeline usa `SqlPackage 170.4.83`, genera primero un DeployReport, rechaza eliminaciones de tablas/columnas, publica con `BlockOnPossibleDataLoss=True` y `DropObjectsNotInSource=False`, y siempre retira la regla temporal del runner y el blob de OneDeploy. API y Function se autentican en SQL con la Managed Identity del ambiente. La ruta de red se habilita mediante `AllowAllWindowsAzureIps`, porque Flex Consumption no expone un conjunto completo y estable de IP de salida; enumerar `possibleOutboundIpAddresses` no cubre todas sus instancias. Los health checks abren la conexión SQL y la API se publica mediante `Publish-AuralyApiPackage.ps1`, compartido con la publicación rápida: se detiene y verifica el proceso anterior y se envía el ZIP con aceptación HTTP asíncrona para evitar que la extracción larga termine en un 502 del intermediario. Azure CLI espera la terminación de esa extracción, con límite de treinta minutos, sin reiniciar ni seguir el arranque. El script exige un identificador nuevo respecto de la publicación anterior, estado exitoso y extracción completa antes de iniciar la API. Una aceptación, un resultado anterior o un error mantienen la API detenida. Este comportamiento usa las opciones documentadas de [Azure CLI](https://learn.microsoft.com/cli/azure/webapp#az-webapp-deploy) y conserva el mismo publicador canónico.

Todo release que incluya `database`, tanto en DEV como en PROD, debe incluir
también `api`, `function` y `admin`. Antes de las migraciones se detienen ambos procesos
y se comprueba que estén detenidos; después se publican los binarios compatibles.
La exigencia de Admin se comprueba sobre `manifest.deploymentComponents`: el
workflow lo publica en su propio job y no lo pasa como componente al adaptador
de nube. API y Function sí deben estar en el subconjunto que ese adaptador va a
publicar. La regresión ejecuta el guard con esta misma separación.
Un release puede archivar `cutover.sql` con comprobaciones de datos de solo lectura.
El publicador verifica su SHA-256 y ejecuta esas comprobaciones antes de detener los
procesos y antes de ejecutar `pre.sql`. Un fallo en la primera comprobación deja
operativo el ambiente. Los cambios de datos y esquema siguen sujetos a `pre.sql`
o `post.sql` y al registro existente de ejecución por hash. En RC68, una sede
activa con rutas hereda su bodega si tiene una sola opción elegible. Si existen
varias opciones o ninguna, se necesita una decisión explícita sobre esa sede.
RC77 incluye la preparación pendiente para promover desde RC50. La clave de
las líneas de comanda cambia en sitio antes del DACPAC, y las sedes con rutas
conservan la configuración existente o reciben su única bodega de venta
elegible. El post valida pedidos e inventario, completa los motivos de caja
pendientes y registra la definición de liberación en el catálogo de permisos.
Las asignaciones existentes de roles y permisos se conservan. Los recibos de
ejecución impiden repetir el ajuste inicial del cupo de sedes.
RC105 admite el salto directo desde RC99. Conserva el traslado de empaques de
RC102 en el procedimiento `ProductPurchasePackagesBackfill` y aplica solo las
concesiones pendientes de edición a los roles administrativos. Los productos
que ya tienen configurado su empaque conservan su valor.
RC124 reúne el salto desde RC105 y los binarios vigentes. El post completa los
catálogos y la conversión de auxiliares de RC106, RC108 y RC113 cuando faltan
sus recibos históricos. Comprueba siempre el control de revisiones contables y
el libro de aportes con índices históricos ausentes. El publicador conserva la
transacción y el recibo único del corte acumulado.
El job del instalador espera que el job de nube termine correctamente, incluida
la comprobación de salud de los binarios compatibles, antes de anunciar el cliente
nuevo. Si el release solo incluye el instalador, el job de nube se omite y la
publicación conserva su comprobación de API. Un fallo del backend bloquea la
publicación del instalador y de Admin.
Al actualizar versión y SHA-256 del instalador se reinicia explícitamente la API
para que su descriptor cargue esos valores, y se espera su salud también cuando
ese job ejecuta solo `pos-installer` dentro de un release que incluía base de datos.
La configuración guardada en Azure no demuestra por sí sola la configuración
efectiva del proceso: la comprobación de descarga debe contrastar versión,
SHA-256 y firma con el manifiesto. En DEV RC5 se reprodujo el descriptor RC4
persistente y se comprobó la descarga RC5 correcta después de reiniciar.
La validación manual dirigida de `quality.yml` permite seleccionar `integration`
o `foundation` y conserva el filtro explícito y el rechazo de cero pruebas.
Así se comprueban los contratos del publicador sin repetir toda la regresión.
Si falla el corte, no se reinician automáticamente los binarios anteriores contra
el esquema nuevo. Para el PUC compartido se conserva la dimensión histórica en
`LegacyBusinessId`; el retorno a binarios anteriores exige una reversión
coordinada y revisada. Después de registrar operaciones con cuentas compartidas
se prefiere corregir hacia adelante, preservando sus movimientos.

La retirada idempotente de los helpers de configuración aceptada se ejecuta
también en la lista revisada previa al DACPAC, después de detener consumidores.
Así el plan no conserva dependencias de funciones que ya no pertenecen al
esquema actual. Se reutiliza `20261113_RetireAcceptedAccountConfiguration.sql`;
no se eliminan documentos, fuentes, trabajos ni partidas.

El catálogo compartido de centros usa TenantId y una respuesta paginada. Admin
debe pertenecer al mismo release para consumir ese contrato; después de la
publicación se recarga el navegador. La migración de snapshots del 2026-09-07
precede al cambio de códigos revisado del 2026-11-13, conservando los valores ya
informados. Códigos duplicados, varios predeterminados o reglas por bodega sin
revisión detienen el corte. El plan de cinco centros de DEV no autoriza cambios
equivalentes ni despliegue a PROD.

Los apartados manuales siguientes son procedimiento de contingencia y bootstrap, no la ruta ordinaria.

### Autenticación de los disparadores de Service Bus

Las Function Apps de DEV y PROD requieren `ServiceBusConnection__fullyQualifiedNamespace`,
`ServiceBusConnection__credential=managedidentity` y `ServiceBusConnection__clientId`
con el identificador de la identidad asignada al ambiente. `main.bicep` declara
estos valores y el preflight comprueba su presencia y el modo de autenticación.
El host de Functions usa esta conexión para activar WhatsApp y campañas; publicar
un mensaje desde el SDK no demuestra que el disparador pueda consumirlo.

## Demostración informativa en DEV

`SeedAlcidesSocarrasDemo.sql` aprovisiona un asistente informativo de prueba solo
en DEV, cuando está disponible el canal autorizado de CJ. El perfil y las
propuestas ficticias tienen una sola fuente en `Agents.SettingsJson`. Por decisión
del usuario, el texto visible usa la voz final del asistente sin avisos de prueba.
`policies` gobierna la presentación de cada mensaje: al menos dos bloques separados,
consultas breves, títulos, viñetas y emojis discretos; el saludo ocupa su propio bloque y
solo se pregunta para aclarar una ambigüedad. `conversationOpening` orienta una
bienvenida amable de hasta 35 palabras, sin autopresentaciones ni una frase fija.
`persona` conserva la identidad del canal y la aclara cuando la persona pregunta
quién responde. Los datos o temas no cubiertos se reconocen cordialmente como
información no disponible, sin inventar respuestas ni prometer gestiones posteriores.
El seed conserva las credenciales
y la identidad del canal al trasladarlo, retira su asociación comercial anterior
y crea una
suscripción con el plan predeterminado de `SeedBillingPlans`, sin renovación
automática. No crea cobros ni copia el historial del tenant anterior.

Después de aplicar el seed, la suscripción de esa WABA en Meta debe usar el
webhook de DEV con su clave de función y el token de verificación efectivo del
ambiente. El traslado en SQL no cambia por sí solo el destino de Meta. Antes de
declararlo listo se verifican el compilador, la vigencia y capacidad de la
suscripción, el handshake del webhook y un turno del runtime.

## Ambiente legado: no borrar

Existe un grupo de recursos anterior, fuera de la infraestructura canónica. No se enumeran aquí sus identificadores para evitar reutilizarlos por error.

Este grupo no forma parte de la infraestructura Auraly nueva y **no debe modificarse ni borrarse** durante un despliegue. Su retiro exige una autorización separada, inventario, respaldo, validación de tráfico y plan de reversión. Ninguno de los scripts de esta carpeta implementa ese retiro.

`PUBLICACION.md` y `docs/azure-functions-flex-onedeploy.md` redirigen a este procedimiento canónico.

## Requisitos locales

- PowerShell 5.1 o superior.
- Azure CLI con Bicep y sesión iniciada.
- Módulos Az: `Az.Accounts`, `Az.Resources`, `Az.Sql`, `Az.Websites` y `Az.ManagedServiceIdentity`.
- .NET SDK 8, Node.js 20 y npm 10.
- `sqlpackage` y `sqlcmd` disponibles.
- Acceso a la suscripción configurada en `Deploy-Auraly.ps1`.
- Rama `main` limpia y actualizada.

Comprobación inicial:

```powershell
git switch main
git pull --ff-only
git status --short
az account show --query '{subscription:id,user:user.name}' -o table
Get-AzContext
```

No se deben escribir contraseñas, tokens, cadenas de conexión ni SAS en archivos versionados, historial de consola o parámetros Bicep permanentes.

## Crear un release reproducible

El mismo release debe desplegarse primero en DEV y después en PROD. La versión tiene formato SemVer, por ejemplo `0.1.0-rc6`.

```powershell
$version = '0.1.0-rc6'
$codeSigningThumbprint = Read-Host 'Huella del certificado Authenticode instalado'
.\infrastructure\azure\New-AuralyRelease.ps1 -Version $version -PrebuiltAdminPackagePath ".\artifacts\admin-package\auraly-admin-$version.zip" -PosApiUrl 'https://api-auraly-dev-w5usmo6w.azurewebsites.net' -ProdPosApiUrl 'https://api-auraly-prod-7sov4nxc.azurewebsites.net' -SigningCertificateThumbprint $codeSigningThumbprint
Get-Content ".\artifacts\releases\$version\manifest.json"
```

El script exige un árbol Git limpio, hace restore bloqueado, build determinístico y pruebas. Requiere el paquete Admin Linux generado para ese mismo commit por el job `admin_build` del workflow canónico y crea:

- `auraly-admin-<version>.zip` y `admin-package.json`, con la compilación Linux y su evidencia
- `auraly-function-<version>.zip`
- `auraly-api-<version>.zip`
- `auraly-database-<version>.dacpac`
- `auraly-pos-<version>.exe`, genérico por tenant y configurado para DEV
- `auraly-pos-prod-<version>.exe`, genérico por tenant y configurado para PROD
- `manifest.json` con commit, herramientas, tamaños, SHA-256 y el alcance inmutable de despliegue fijado por el workflow

Los dos instaladores nacen del mismo commit, quedan firmados y archivados en el
mismo release inmutable. La promoción no recompila ni modifica binarios: el
pipeline selecciona el instalador correspondiente al ambiente y valida su hash
antes de publicarlo como `Auraly-POS-Setup.exe`.

Los releases son inmutables: no se reemplaza una carpeta existente. Para una corrección se crea una versión nueva.

Cada ambiente también aprovisiona un Azure Key Vault fiscal independiente. La identidad administrada de la API tiene permisos RBAC para importar los PFX/P12 cargados desde el onboarding y administrar sus secretos asociados. El App Service recibe `Auraly__Fiscal__CredentialStore=AzureKeyVault` y `Auraly__Fiscal__KeyVaultUri`; los certificados de clientes no se incluyen en app settings ni en el paquete de despliegue.

## Aprovisionamiento inicial o cambio de infraestructura

Este apartado crea o actualiza recursos. No publica los binarios de Function/API ni el esquema de la base.

Primero solicitar los secretos sin dejarlos en texto plano:

```powershell
$version = '0.1.0-rc6'
$sqlPassword = Read-Host 'SQL administrator password' -AsSecureString
$jwtSecret = Read-Host 'JWT secret' -AsSecureString
$offlineLeaseSigningPrivateKeyPem = Read-Host 'Offline lease signing private key (PKCS#8 PEM)' -AsSecureString
$webPushPublicKey = Read-Host 'Web Push VAPID public key (Base64 URL)'
$webPushPrivateKey = Read-Host 'Web Push VAPID private key (Base64 URL)' -AsSecureString
$fiscalProtectionKey = Read-Host 'Fiscal protection key (Base64, 32 bytes)' -AsSecureString
$whatsAppVerifyToken = Read-Host 'WhatsApp verify token' -AsSecureString
```

Las claves de firma offline y VAPID son obligatorias para DEV y PROD. Deben obtenerse del almacén secreto del ambiente y conservarse entre despliegues: rotar VAPID invalida las suscripciones Push existentes y rotar la firma offline invalida los accesos offline emitidos con la clave anterior. Nunca se guardan en el repositorio ni en el manifiesto del release.

Desplegar una sola vez el recurso compartido y luego cada ambiente. Antes de `Apply`, ejecutar `Validate` y revisar `WhatIf`:

```powershell
.\infrastructure\azure\Deploy-Auraly.ps1 -Mode Validate -Scope Shared -ReleaseVersion $version -IncludeSharedAudio
.\infrastructure\azure\Deploy-Auraly.ps1 -Mode WhatIf  -Scope Shared -ReleaseVersion $version -IncludeSharedAudio
.\infrastructure\azure\Deploy-Auraly.ps1 -Mode Apply   -Scope Shared -ReleaseVersion $version -IncludeSharedAudio

.\infrastructure\azure\Deploy-Auraly.ps1 -Mode Validate -Scope Dev -ReleaseVersion $version -SqlAdministratorPassword $sqlPassword -JwtSecret $jwtSecret -OfflineLeaseSigningPrivateKeyPem $offlineLeaseSigningPrivateKeyPem -WebPushPublicKey $webPushPublicKey -WebPushPrivateKey $webPushPrivateKey -FiscalSecretProtectionKey $fiscalProtectionKey -WhatsAppVerifyToken $whatsAppVerifyToken -SeedAppConfiguration
.\infrastructure\azure\Deploy-Auraly.ps1 -Mode WhatIf  -Scope Dev -ReleaseVersion $version -SqlAdministratorPassword $sqlPassword -JwtSecret $jwtSecret -OfflineLeaseSigningPrivateKeyPem $offlineLeaseSigningPrivateKeyPem -WebPushPublicKey $webPushPublicKey -WebPushPrivateKey $webPushPrivateKey -FiscalSecretProtectionKey $fiscalProtectionKey -WhatsAppVerifyToken $whatsAppVerifyToken -SeedAppConfiguration
.\infrastructure\azure\Deploy-Auraly.ps1 -Mode Apply   -Scope Dev -ReleaseVersion $version -SqlAdministratorPassword $sqlPassword -JwtSecret $jwtSecret -OfflineLeaseSigningPrivateKeyPem $offlineLeaseSigningPrivateKeyPem -WebPushPublicKey $webPushPublicKey -WebPushPrivateKey $webPushPrivateKey -FiscalSecretProtectionKey $fiscalProtectionKey -WhatsAppVerifyToken $whatsAppVerifyToken -SeedAppConfiguration
```

Para PROD se repiten las últimas tres líneas con `-Scope Prod`. No usar `-Scope All` en una liberación normal: la promoción debe permitir validar DEV antes de tocar PROD.

Si el administrador Entra no puede inferirse desde la sesión, pasar también `-SqlEntraAdministratorLogin` y `-SqlEntraAdministratorObjectId`. Conviene entregar explícitamente una contraseña SQL administrada; si se omite, el script genera una aleatoria que no podrá reutilizarse después para publicar el DACPAC.

## Desplegar DEV

### Publicar el instalador POS del release

El instalador pertenece al release inmutable y no contiene tenant ni credenciales. Después de aplicar la infraestructura DEV y antes de publicar la API, se carga en el contenedor privado `downloads`; la API lo entrega autenticado y publica su SHA-256:

```powershell
$installer = ".\artifacts\releases\$version\auraly-pos-$version.exe"
az storage blob upload --account-name 'stauralydevw5usmo6w' `
  --container-name 'downloads' --name 'Auraly-POS-Setup.exe' `
  --file $installer --auth-mode login --overwrite true
```

`Deploy-Auraly.ps1` toma el SHA-256 del manifiesto y configura `PosInstaller__Version` y `PosInstaller__Sha256`. El preflight rechaza un release sin metadatos íntegros.


### 1. Aprovisionamiento inicial de la base de datos DEV

Obtener el `ClientId` de la identidad y solicitar la contraseña SQL:

```powershell
$version = '0.1.0-rc6'
$sqlPassword = Read-Host 'DEV SQL administrator password' -AsSecureString
$identity = Get-AzUserAssignedIdentity -ResourceGroupName 'RG-AURALY-DEV' -Name 'id-auraly-dev'

.\infrastructure\azure\Publish-AuralyDatabase.ps1 `
  -ResourceGroupName 'RG-AURALY-DEV' `
  -ServerName 'sql-auraly-dev-w5usmo6w' `
  -DatabaseName 'auraly-dev' `
  -SqlAdministratorLogin 'auralyadmin' `
  -SqlAdministratorPassword $sqlPassword `
  -ManagedIdentityName 'id-auraly-dev' `
  -ManagedIdentityClientId $identity.ClientId `
  -DeploymentEnvironment dev `
  -BootstrapAdminPasswordHash $env:AURALY_BOOTSTRAP_ADMIN_PASSWORD_HASH `
  -DacpacPath ".\artifacts\releases\$version\auraly-database-$version.dacpac"
```

El script crea una regla de firewall temporal para la IP del operador, verifica que la base esté vacía, publica el DACPAC, autoriza la identidad administrada y elimina la regla temporal al finalizar. Para actualizar una base existente, usa el flujo de release con el componente `database` y un `pre.sql` o `post.sql` archivado en el manifiesto.

### 2. Function DEV (Flex Consumption)

Flex Consumption se despliega con OneDeploy desde un blob privado. No usar `az functionapp deployment source config-zip`: ese flujo puede quedar bloqueado y no es el mecanismo correcto para este plan.

Este bloque es el procedimiento completo para DEV. Detecta si el operador ya tenía el rol y solo retira el permiso si lo creó durante esta ejecución:

```powershell
$version = '0.1.0-rc6'
$resourceGroup = 'RG-AURALY-DEV'
$storage = 'stauralydevw5usmo6w'
$function = 'func-auraly-dev-w5usmo6w'
$container = 'auraly-deploy'
$blob = "auraly-function-$version-$([guid]::NewGuid().ToString('N')).zip"
$zip = (Resolve-Path ".\artifacts\releases\$version\auraly-function-$version.zip").Path
$role = 'Storage Blob Data Contributor'
$operatorObjectId = (az ad signed-in-user show --query id -o tsv).Trim()
$storageScope = (az storage account show -g $resourceGroup -n $storage --query id -o tsv).Trim()
$existingRoleId = az role assignment list --assignee-object-id $operatorObjectId `
  --scope $storageScope --role $role --query '[0].id' -o tsv
$existingRoleId = "$existingRoleId".Trim()
$createdRoleId = $null
$blobUploaded = $false
$packageUri = $null

try {
  if (-not $existingRoleId) {
    $createdRoleId = (az role assignment create --assignee-object-id $operatorObjectId `
      --assignee-principal-type User --scope $storageScope --role $role `
      --query id -o tsv).Trim()
  }

  # RBAC puede tardar unos minutos en propagarse.
  for ($attempt = 1; $attempt -le 12; $attempt++) {
    az storage blob upload --account-name $storage --container-name $container `
      --name $blob --file $zip --auth-mode login --overwrite true
    if (-not $LASTEXITCODE) {
      $blobUploaded = $true
      break
    }
    if ($attempt -eq 12) { throw 'No se pudo subir el paquete de Function.' }
    Start-Sleep -Seconds 10
  }

  $expiry = [DateTime]::UtcNow.AddHours(2).ToString('yyyy-MM-ddTHH:mmZ')
  $packageUri = (az storage blob generate-sas --account-name $storage `
    --container-name $container --name $blob --permissions r --expiry $expiry `
    --auth-mode login --as-user --full-uri -o tsv).Trim()
  if (-not $packageUri) { throw 'No se pudo crear el SAS de delegación.' }

  # Evita que az.cmd interprete los & de la URL SAS.
  $azPython = 'C:\Program Files\Microsoft SDKs\Azure\CLI2\python.exe'
  & $azPython -IBm azure.cli deployment group create `
    --name "auraly-dev-function-$version" `
    --resource-group $resourceGroup `
    --template-file '.\infrastructure\azure\function-onedeploy-v2.bicep' `
    --parameters "functionAppName=$function" 'location=eastus2' "packageUri=$packageUri"
  if ($LASTEXITCODE) { throw 'OneDeploy falló.' }

  az functionapp config appsettings set -g $resourceGroup -n $function `
    --settings "Release__Version=$version"
  if ($LASTEXITCODE) { throw 'No se pudo registrar Release__Version.' }
}
finally {
  $packageUri = $null
  if ($blobUploaded) {
    az storage blob delete --account-name $storage --container-name $container `
      --name $blob --auth-mode login
  }
  if ($createdRoleId) {
    az role assignment delete --ids $createdRoleId
  }
}
```

Nunca habilitar claves compartidas ni acceso público al contenedor para simplificar el despliegue. El SAS existe solo en memoria, es de solo lectura y caduca en dos horas.

### 3. Web API DEV

```powershell
az webapp deploy -g 'RG-AURALY-DEV' -n 'api-auraly-dev-w5usmo6w' `
  --src-path ".\artifacts\releases\$version\auraly-api-$version.zip" `
  --type zip --restart true --clean true

az webapp config appsettings set -g 'RG-AURALY-DEV' -n 'api-auraly-dev-w5usmo6w' `
  --settings "Release__Version=$version"
```

El plan DEV es F1 y puede suspenderse al agotar su cuota diaria; esto no indica por sí solo un defecto del release.

### 4. Admin DEV

El Admin se publica únicamente desde `.github/workflows/deploy-auraly-release.yml`.
El job `admin_build` compila en Linux una sola vez desde `origin/main`. El builder
valida commit, versión, plataforma, tamaño y hash; incluye el ZIP y su evidencia
en el manifiesto inmutable común. DEV y PROD descargan y validan ese mismo archivo
con `Test-AuralyReleaseArtifacts.ps1`; la acción SWA utiliza `skip_app_build` y
`skip_api_build`. No hay workflow independiente ni recompilación al promover.
Una versión anterior sin ese paquete no obtiene un fallback: requiere un release
nuevo probado en DEV. Se conservan los secretos existentes:

- `AZURE_STATIC_WEB_APPS_API_TOKEN_AURALY_DEV`
- `AZURE_STATIC_WEB_APPS_API_TOKEN_AURALY_PROD`

La publicación real a PROD sigue requiriendo una orden explícita del usuario.

## Desplegar PROD

Solo promover exactamente el mismo `$version` y los mismos hashes aprobados en DEV. Verificar que el commit del manifiesto sea el esperado:

```powershell
$version = '0.1.0-rc6'
$manifest = Get-Content ".\artifacts\releases\$version\manifest.json" | ConvertFrom-Json
$manifest | Select-Object version,commit,dirty,createdUtc
$manifest.artifacts | Format-Table name,bytes,sha256
```

Repetir el procedimiento de base de datos con:

- Resource group: `RG-AURALY-PROD`
- Server: `sql-auraly-prod-7sov4nxc`
- Database: `auraly-prod`
- Identity: `id-auraly-prod`

Desplegar Function con el mismo OneDeploy, sustituyendo:

- Storage: `stauralyprod7sov4nxc`
- Function: `func-auraly-prod-7sov4nxc`
- Resource group: `RG-AURALY-PROD`

Desplegar Web API:

```powershell
az webapp deploy -g 'RG-AURALY-PROD' -n 'api-auraly-prod-7sov4nxc' `
  --src-path ".\artifacts\releases\$version\auraly-api-$version.zip" `
  --type zip --restart true --clean true

az webapp config appsettings set -g 'RG-AURALY-PROD' -n 'api-auraly-prod-7sov4nxc' `
  --settings "Release__Version=$version"
```

El Admin PROD se publica con el workflow descrito arriba.

## Validación posterior

Comprobar versión, salud, configuración y que no quedaron permisos temporales:

```powershell
$devFunction  = 'https://func-auraly-dev-w5usmo6w.azurewebsites.net/api/health'
$prodFunction = 'https://func-auraly-prod-7sov4nxc.azurewebsites.net/api/health'
$prodSwagger  = 'https://api-auraly-prod-7sov4nxc.azurewebsites.net/swagger/index.html'

Invoke-RestMethod $devFunction
Invoke-RestMethod $prodFunction
Invoke-WebRequest $prodSwagger -UseBasicParsing | Select-Object StatusCode
```

Además:

- Ejecutar las pruebas de consola contra DEV y luego un smoke test controlado contra PROD.
- Confirmar que `Release__Version` coincide con el manifiesto.
- Confirmar que Function y API leen App Configuration con Managed Identity.
- Confirmar acceso a SQL sin cadenas con contraseña en App Settings.
- Confirmar que el blob temporal de OneDeploy fue eliminado.
- Confirmar que el rol temporal del operador sobre Storage fue retirado.
- Revisar errores y throttling en Application Insights.
- No considerar un HTTP 200 suficiente: validar una conversación y una reserva completa.

## Reversión

- Function y API: solo se puede volver a una versión compatible con el esquema y los snapshots ya aceptados. Después del corte de cartera/bancos no se reinician escritores anteriores que creen obligaciones sin vínculo o utilicen el auxiliar compartido. Un fallo mantiene detenidos los hosts afectados y requiere corregir hacia adelante con binarios compatibles; nunca se reinicia automáticamente el paquete viejo.
- Admin: promover un release compatible ya probado en DEV por el pipeline canónico; no recompilar ni usar una publicación independiente. Si hace falta revertir código, crear y probar un nuevo release desde `origin/main`.
- Base de datos: no existe rollback destructivo automático. Antes de cambios incompatibles, verificar Point-in-Time Restore y preparar una migración compensatoria. `DropObjectsNotInSource=False` protege objetos no presentes en el DACPAC, pero no reemplaza un plan de datos.
- Infraestructura: corregir Bicep y volver a desplegar incrementalmente después de `WhatIf`; no borrar el resource group como mecanismo de rollback.

### Condiciones para promover el corte de cartera y bancos

El ensayo físico del 7 de noviembre está documentado en
`docs/implementation/accounting-operational-design.md`. La copia temporal se
eliminó después de conciliar datos y probar el sistema desde la pantalla.
No se reinicia contabilidad ni se recalculan obligaciones históricas para publicar.

Antes de una promoción autorizada a PROD:

- Usar el mismo release inmutable y alcance que terminaron correctamente en DEV, con sus checks de calidad y regresión; no recompilarlo para producción.
- Confirmar nuevamente la recuperación a un punto en el tiempo. La consulta de solo lectura del 7 de noviembre confirmó producción en línea con siete días de retención; no constituye una restauración ejecutada.
- Registrar importes y estados de CxC/CxP, pagos, aplicaciones e histórico contable antes del corte y conciliarlos después, distinguiendo únicamente operaciones nuevas demostrables. Conservar pagadas las obligaciones ya saldadas.
- Pasar el preflight canónico de copia de imágenes al almacenamiento del tenant del ambiente. El usuario aplazó la prueba real de subida/lectura en producción; la entrega de DEV no la certifica.
- Detener ambos escritores antiguos antes de migrar mediante el pipeline; iniciar solo los paquetes compatibles y verificar versión, salud con acceso SQL y los recorridos comerciales/financieros del tenant afectado.
- Conservar explícita la limitación de las diez partidas bancarias históricas sin banco demostrable: permanecen en el mayor, pero su conciliación bancaria histórica requiere resolver la atribución. No repartirlas automáticamente ni presentar una conciliación parcial como completa.

La aprobación para DEV no autoriza ejecutar esta promoción. Ningún ensayo ni
HTTP de salud constituye una garantía de ausencia absoluta de fallos.

## Archivos operativos

- `Deploy-Auraly.ps1`: valida, previsualiza y aplica infraestructura.
- `main.bicep`: recursos aislados por ambiente y RBAC.
- `shared-ai.bicep`: Azure AI Foundry compartido.
- `New-AuralyRelease.ps1`: release reproducible y manifiesto.
- `Publish-AuralyDatabase.ps1` aprovisiona una base vacía y autoriza la identidad administrada.
- `Publish-AuralyReleasePipeline.ps1`: publicación idempotente de DB, Function, API e instalador opcional desde GitHub Actions.
- `Initialize-AuralyGitHubOidc.ps1`: bootstrap único de identidad federada, RBAC, SQL y variables de GitHub.
- `function-onedeploy-v2.bicep`: publicación de Function Flex mediante OneDeploy.
- `Sync-AuralySqlFirewall.ps1`: declara y verifica la ruta de servicios Azure hacia SQL; la autenticación continúa siendo Managed Identity.

Los scripts no eliminan el ambiente legado. Cualquier tarea de retiro debe documentarse y aprobarse como operación independiente.
