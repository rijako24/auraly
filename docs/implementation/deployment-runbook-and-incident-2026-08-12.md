# Despliegue reproducible de Auraly y lecciones del primer DEV

Fecha: 2026-08-12  
Estado: procedimiento obligatorio para DEV y producción

## Resultado que se protege

Un despliegue no comienza subiendo archivos. Primero demuestra que el mismo
release inmutable tiene binarios, esquema, infraestructura y configuración de
runtime compatibles. DEV es la compuerta obligatoria de producción: el mismo
`manifest.json` y los mismos hashes se promueven; nunca se recompila para
producción.

El job `cloud` evalúa explícitamente `always()`, cancelación, éxito de `release`
y el alcance archivado. En producción `admin_build` se omite porque se promueve
el paquete de DEV; esa omisión no puede saltar el corte de API, Function y base
de datos por propagación de dependencias. Instalador, Admin y verificación sólo
admiten `cloud=skipped` cuando el manifiesto no exige componentes cloud. Si los
exige y el job se omite, no se publica el resto ni se declara éxito.

El Admin también pertenece a ese manifiesto: `admin_build` prepara una compilación
Linux, el builder verifica su commit/versión/plataforma/hash y archiva el ZIP con
API, Function, DACPAC e instaladores. El job Admin sólo valida y extrae ese paquete;
SWA omite ambas compilaciones. No se conserva el workflow independiente que
recompilaba la interfaz al promover. Una versión sin paquete Admin no se promueve
con una excepción silenciosa; se prepara un release nuevo y se prueba primero en DEV.
La comprobación final incluye navegador real (autenticación, proxy, recursos
estáticos y pantallas afectadas), porque empaquetar y recibir HTTP 200 no demuestra
que el backend administrado de Next.js funcione.

El procedimiento evita la secuencia lenta que ocurrió en el primer despliegue:
publicar, esperar el arranque, descubrir una clave con nombre incorrecto,
corregir y volver a publicar.

## Topología de mensajes: operación, contabilidad y fiscalidad desacopladas

Auraly usa carriles con responsabilidades explícitas; ningún botón de la UI escribe asientos directamente:

- `auraly-document-processing`: cola operacional ordenada. `SessionId = BusinessId`, `MessageId = MovementId`, un documento por mensaje. Procesa únicamente inventario, kardex y costo físico de documentos que mueven existencias, y guarda sus señales derivadas en outbox.
- `auraly-accounting-processing`: cola del motor contable. Genera asientos balanceados e idempotentes, PUC, centros de costo, retenciones y proyecciones contables. Un fallo contable se reintenta o va a intervención sin duplicar ni revertir el documento operacional confirmado.
- `auraly-fiscal-processing`: generación, firma, envío y consulta DIAN. Está separada para que la latencia de un proveedor externo no bloquee operación ni contabilidad.
- `auraly-sales-reporting`: construye las proyecciones y consolidados de ventas sin consultar las tablas operacionales en cada reporte.

No se crean colas por cada tipo documental. Ventas, entradas, conteos, ajustes,
traslados, conversiones, averías y devoluciones que tengan efecto físico entran
por la cola operacional. Notas débito/crédito, pagos, comprobantes y cualquier
documento exclusivamente financiero entran directamente por la cola contable y
no crean job ni cursor operacional.
## Causas encontradas y corrección permanente

| Falla observada | Causa raíz | Protección permanente |
| --- | --- | --- |
| La API no encontraba SQL | Solo existía `ConnectionStrings:DefaultConnection`; el host canónico exige `ConnectionStrings:Auraly` | Bicep y App Configuration publican la clave canónica |
| Una configuración remota vacía anulaba App Service | Azure App Configuration se cargaba después del entorno | Las variables de entorno se vuelven a agregar al final y una prueba de arquitectura protege el orden |
| La protección fiscal detenía el arranque | Faltaba una clave Base64 de 32 bytes | Parámetro Bicep seguro y preflight que valida formato/longitud sin mostrar el valor |
| JWT no era reconocido | IaC usaba `Jwt__*`; la API usa `Authentication__Jwt__*` | Un único contrato canónico y prueba que prohíbe los nombres anteriores |
| Service Bus exigía cadena de conexión | El host no reutilizaba la fábrica de identidad administrada | API usa `ServiceBusConnection__fullyQualifiedNamespace` y `clientId`; no se versionan secretos |
| Las entidades del motor no existían | La infraestructura no declaraba el ciclo documental completo | Bicep declara exactamente operación, contabilidad, fiscal y reporting con sesiones y DLQ |
| `az webapp deploy` falló por el certificado del proxy local | Problema del cliente local, no del paquete | La publicación puede usar Kudu autenticado; nunca se desactiva la validación TLS |
| El primer diagnóstico tomó varios ciclos | No existía contrato de preflight de extremo a extremo | `Test-AuralyDeploymentReadiness.ps1` falla antes de publicar y lista exactamente el dato faltante |

## Contrato canónico de runtime de la API

El preflight exige, sin imprimir valores:

- `AppConfiguration__Endpoint`;
- `AZURE_CLIENT_ID`;
- `ServiceBusConnection__fullyQualifiedNamespace`;
- `ServiceBusConnection__clientId`;
- los nombres de las colas operacional, contable, fiscal y reporting;
- `Auraly__Fiscal__SecretProtectionKey` (Base64, 32 bytes);
- `Auraly__Integrations__SecretProtectionKey` (Base64, 32 bytes; cifra las credenciales Wompi almacenadas por ambiente);
- `Authentication__Jwt__Issuer`;
- `Authentication__Jwt__Audience`;
- `Authentication__Jwt__SigningKey` (mínimo 32 bytes);
- `Auraly__PosSynchronization__WebPubSub__Endpoint`;
- `Auraly__PosSynchronization__WebPubSub__ManagedIdentityClientId`;
- `Auraly__PosSynchronization__WebPubSub__Hub`;
- `Release__Version`.

Los secretos no se pasan por `appsettings.json`, el repositorio, el manifiesto,
la salida de CI ni la documentación.

La API que genera Carta v3 con Chromium usa `start-api.sh` y
`WEBSITES_CONTAINER_START_TIME_LIMIT=900`, declarados en Bicep y aplicados por
`Publish-AuralyReleasePipeline.ps1` antes de cargar el ZIP. La primera instalación
del navegador y sus bibliotecas en DEV excedió el límite predeterminado de 230 s;
el presupuesto de 900 s cubre ese arranque frío y mantiene un fallo acotado.
El script debe registrar `Auraly PDF runtime ready` y la API responder `/health`.
Los paquetes anteriores sin ese script conservan el arranque dotnet para rollback.
No se regeneran binarios para corregir únicamente estos ajustes de infraestructura.

Web PubSub se declara en el mismo resource group de cada ambiente. DEV y
producción usan `Free_F1` mientras la carga medida permanezca dentro de 20
conexiones concurrentes y 20.000 mensajes diarios. La promoción a `Standard_S1`
requiere una decisión explícita basada en capacidad, costo y SLA, además de una
ventana de mantenimiento porque el cambio de nivel puede alterar la IP pública y
la propagación DNS. La API publica con la identidad administrada de Auraly y el
rol `Web PubSub Service Owner`; la autenticación local del recurso permanece
deshabilitada.

## Flujo rápido de DEV

1. Partir de `main` limpio y actualizado.
2. Ejecutar el workflow canónico `deploy-auraly-release.yml` para DEV. Su job
   Linux prepara Admin y `New-AuralyRelease.ps1` verifica ese paquete, compila y
   ejecuta las regresiones antes de producir el manifiesto común.
3. Ejecutar preflight local:

```powershell
$version = '0.2.0-rc4'
.\infrastructure\azure\Test-AuralyDeploymentReadiness.ps1 `
    -Environment Dev -ReleaseVersion $version -LocalOnly
```

4. Aplicar IaC mediante `Validate`, `WhatIf` y `Apply`; revisar el resultado de
   `WhatIf`, especialmente SKU, identidades, configuración y recursos nuevos.
5. Publicar DACPAC, API, Function y frontend desde los artefactos del mismo
   manifiesto. No recompilar entre componentes.
   El job de DEV verifica el acceso de lectura a App Configuration justo después
   del inicio de sesión de Azure y antes de publicar la base; así obtiene el token
   del plano de datos y falla temprano sin mostrar valores de configuración.
6. Ejecutar el preflight remoto:

```powershell
.\infrastructure\azure\Test-AuralyDeploymentReadiness.ps1 `
    -Environment Dev -ReleaseVersion $version
```

7. Ejecutar las regresiones UI contra DEV y conservar el informe como evidencia
   del release.

El frontend no se publica automáticamente al hacer push a `main`. Los cambios
de contrato pasan por `deploy-auraly-release.yml`, cuyo job de Admin depende de
la publicación del backend. La publicación independiente de Admin conserva
únicamente el disparo manual para cambios compatibles. El 14-11-2026 el disparo
automático anterior adelantó la captura que exige zona horaria al backend que
todavía no la entregaba; ese estado intermedio no certifica el despliegue.

CI y el constructor del release ejecutan todos los casos de integración en dos
procesos consecutivos: `Isolation!=FreshProcess` y `Isolation=FreshProcess`.
Solo el caso de 500 partidas/formas lleva esa marca; los otros seis del grupo
de aceptación continúan en la regresión completa. El segundo proceso empieza
después de liberar el host de regresión y su carga acumulada. No se
omiten pruebas, aumentan tiempos ni eliminan las comprobaciones de presión de
memoria, latencia o viajes SQL. Ambos cierran los servidores de compilación
antes de las pruebas, para no conservar los nodos MSBuild y el compilador de la
solución mientras se miden SQL y las consultas locales de la aplicación.
El benchmark de centros de costo usa una base
aislada que elimina el fixture; no borra 10.000 principales comprobando FKs
contra la historia financiera de escenarios ajenos. Los casos de anticipos que
inspeccionan una página usan su propio proveedor, igual que los de clientes,
para que otras pruebas no desplacen su factura fuera de la página consultada.

Los contactos iniciales de `SeedSystemAgentTemplatesAndInboundContacts.sql`
se crean únicamente si no existen ni su identificador ni su clave de negocio y
teléfono normalizado. Una publicación posterior conserva identidad, teléfono,
agente, capacidades y estado de los contactos administrados. El alta usa las
claves indexadas existentes en una sola sentencia con protección de rango;
no reidentifica ni reactiva contactos para resolver una colisión. La regresión
`InboundContactSeedTests` ejecuta el seed real repetidamente sobre un contacto
editado e inactivo y sobre un teléfono ya registrado con otro identificador.

Los traslados históricos de canales Luis → CJ → Medidental → Digital Shop → CJ
se retiraron de `PostDeployment.sql`: no se vuelven a ejecutar al publicar.
Sus versiones aplicadas permanecen en el historial de Git. La configuración
vigente pertenece a la administración de canales, incluidos propietario,
identificadores Meta, token y estado activo/inactivo. `SeedCJWhatsAppNumber.sql`
solo da de alta la configuración inicial de DEV cuando no hay canal para CJ
ni están registrados su ID inicial o su identificador Meta. Un canal sin token
se crea inactivo; las publicaciones posteriores no lo reactivan, trasladan ni
sobrescriben sus credenciales. Las migraciones puntuales de configuración no
deben permanecer en el bloque recurrente después de aplicarse.
El seed informativo de Alcides tampoco repite el traslado CJ → Alcides: solo
configura la demostración cuando el canal ya está asignado a ese negocio y a
su agente desde administración, sin reasignar números ni borrar sus bodegas.

## Promoción segura a producción

Producción se bloquea si falta cualquiera de estos puntos:

- PR con revisión técnica favorable registrada, hallazgos bloqueantes resueltos y commit en `main`;
- árbol limpio;
- release inmutable creado con Node.js 20.19 o superior;
- hashes y tamaños coincidentes;
- DEV desplegado con exactamente la misma versión;
- preflight DEV saludable;
- DACPAC probado contra una base aislada;
- regresión UI de DEV aprobada;
- `WhatIf` de producción revisado;
- respaldo y plan de reversión identificados;
- aprobación explícita para producción.

Después se promueven los mismos ZIP/DACPAC y se ejecuta:

```powershell
.\infrastructure\azure\Test-AuralyDeploymentReadiness.ps1 `
    -Environment Prod -ReleaseVersion $version
```

No se modifica `RG-AURALY-DEV` ni recursos heredados durante esta promoción.

## Diagnóstico rápido

Si la API no está saludable:

1. no volver a desplegar inmediatamente;
2. ejecutar el preflight y corregir el primer contrato incumplido;
3. consultar el evento de arranque y el log de contenedor, sanitizando secretos;
4. distinguir configuración, infraestructura, base de datos y binario;
5. volver a publicar solo si cambió el binario; una corrección puramente de
   infraestructura no requiere regenerar el ZIP;
6. crear una nueva versión si cambió código. Nunca sobrescribir una carpeta de
   release existente.

## Evidencia del ciclo actual

- Release previo construido: `0.2.0-rc3`, commit
  `0dd0ef87a2d4a947a0f5b7a66c00fe31e65b2130`.
- Build .NET: 0 errores y 0 advertencias.
- Pruebas legacy: 730 correctas.
- Foundation: 166 correctas después de la protección de precedencia.
- POS Edge: 23 correctas.
- Integración SQL/RabbitMQ: 129 correctas.
- Frontend: 58 rutas generadas.
- DACPAC: compilado y desplegado en DEV.
- Function DEV `0.2.0-rc2`: saludable.
- Frontend DEV: desplegado correctamente.
- API `0.2.0-rc3`: el binario fue publicado, y el diagnóstico reveló los
  contratos de autenticación/Service Bus que ahora quedan protegidos por IaC y
  preflight. No se considera una validación remota completa hasta que una nueva
  versión incorpore estas correcciones y pase salud.

## Regla de cierre

“Desplegado” significa: artefactos verificados, infraestructura compatible,
base actualizada, servicios saludables y regresiones ejecutadas. Una carga ZIP
exitosa por sí sola no completa un despliegue.

### Cierre remoto de `0.2.0-rc4` en DEV

Fecha de verificacion: 2026-08-12 (America/Bogota).

- API `api-auraly-dev-w5usmo6w`: `Running`, `/health` devuelve `200 Healthy`.
- Worker `func-auraly-dev-w5usmo6w`: `Running`, publicado mediante OneDeploy y
  etiquetado con `Release__Version=0.2.0-rc4`.
- Frontend `proud-moss-0d9cf540f.7.azurestaticapps.net`: `/login` devuelve 200.
- Service Bus: cuatro colas activas, con sesiones obligatorias y `MaxDeliveryCount=10`.
- Web PubSub `wps-auraly-dev-w5usmo6w`: `Free_F1`, aprovisionado y con
  autenticacion local deshabilitada.
- El paquete temporal de OneDeploy y el rol temporal de carga se eliminaron al
  terminar.
- El preflight remoto pasa y ahora valida API, worker, versiones, configuracion,
  colas, sesiones, Web PubSub y salud HTTP.

En ese cierre histórico la infraestructura de producción declaraba Web PubSub
`Standard_S1`, pero no se aplicó ninguna mutación en `RG-AURALY-PROD` durante la
promoción a DEV. La declaración vigente fue reducida posteriormente a `Free_F1`
tras medir un máximo de 7 conexiones concurrentes y menos de 1 MiB de tráfico
entre el 14 y el 22 de septiembre de 2026.

### Configuración revisada de crédito de Megafruver (2026-11-25)

`infrastructure/azure/ReviewedMegafruverCredit20261125.sql` conserva la receta
explícita del corte rc32: completa únicamente la función financiera y el lado
de saldo vacíos de la cuenta 130505 verificada y activa la forma de crédito
creada por ese despliegue. No modifica la clasificación, identidad, movimientos
ni saldos históricos. Sus identificadores son el alcance de esta operación
administrativa, no una excepción del motor.

Se ejecuta con el parámetro SQL ligado `@Apply bit`: `0` valida y revierte;
`1` confirma. Se ensayó, confirmó y repitió sin duplicar efectos, comprobando
`PaymentMethodAccountReadiness` y `PaymentMethodDetails`. La receta rechaza
identidades o configuraciones distintas; no forma parte de un seed general ni
se ejecuta automáticamente para otros clientes. Para revertir su disponibilidad
se desactiva la forma mediante el catálogo canónico; no se revierten partidas ni
se borran metadatos mientras existan documentos que dependan de ellos.

### Incidente de conectividad del login BFF

- Sintoma: la pagina y la API respondian 200, pero el login devolvia
  `Error de conexion con el servidor`.
- Causa: el Static Web App no tenia `AURALY_API_URL`; la ruta BFF no podia
  construir la URL del backend.
- Correccion: `main.bicep` administra ese App Setting con el hostname real de la
  API. El preflight publica credenciales deliberadamente invalidas y exige 401,
  demostrando que el navegador alcanza la API sin depender de un usuario real.
