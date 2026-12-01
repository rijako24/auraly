# Auraly POS desktop installer evidence

Date: 2026-07-30

## Artifact

- File: `artifacts/auraly-pos/Auraly POS Setup.exe`
- Size: 112,447,488 bytes
- SHA-256: `BC51E711A9F23E2666BFD922D851DA79B7D37846C47B7D4F369713E0F95F5016`
- Reproducible build: `scripts/Build-AuralyPosInstaller.ps1`

The installer bundles the Auraly desktop launcher, the production Next.js
standalone build, Node.js runtime and the self-contained POS Edge host. It
preserves `%LOCALAPPDATA%\Auraly\PosEdge` during an update.

## Descarga autenticada desde la web (2026-11-26)

La API conserva el manifiesto, la autorización y el hash publicados. La descarga
firma únicamente el archivo seleccionado por configuración del servidor y devuelve
una redirección temporal, no los bytes del ejecutable. `IApplicationFileUrlResolver`
extiende el mismo `BlobMediaUrlResolver` y comparte su firma de solo lectura de
quince minutos y su clave de delegación; no publica el contenedor ni crea otro
almacén o servicio de descarga. Una consulta de propiedades verifica el archivo
y conserva el 404 sin descargarlo.

El BFF conserva manualmente esa redirección y `Location` únicamente para la ruta
canónica del instalador. Así el navegador descarga desde Blob Storage sin pasar
el archivo grande por la respuesta de Static Web Apps. El resto de rutas conserva
el seguimiento de redirecciones existente. La respuesta usa `Cache-Control:
no-store` para no conservar una firma vencida.

El actualizador nativo deja sus cookies en `CookieContainer`, limitadas al origen
web, y permite la redirección sin enviar sus cookies de sesión al host del archivo.
Los controles de SHA-256 y firma del publicador y la instalación siguen en sus
propietarios originales. Las pruebas de descarga cubren autorización, 404,
redirección sin transferencia en el BFF y aislamiento de cookies en Desktop.

## Prueba local aislada (2026-09-22)

`Build-AuralyPosInstaller.ps1 -PayloadOnly -ApiUrl http://127.0.0.1:5097
-WebPort 57830 -EdgePort 57831` construye el mismo payload de Desktop sin
publicarlo ni instalarlo sobre otra versión. Los puertos predeterminados del
instalador siguen siendo 47830/47831. Antes de ejecutar el Desktop de prueba,
`AURALY_POS_DATA_DIRECTORY` permite elegir una carpeta absoluta independiente
para SQLite, claves, enrolamiento, WebView2, impresión y logs. Desktop conserva
su propietario de procesos y reinicios; el mutex distingue esa carpeta del
perfil instalado. Sin la variable, se conserva el comportamiento instalado.

La API y su base de prueba deben configurarse por separado. Un payload que use
una API local no publica cambios en Azure. Esta modalidad permite probar desde
el login y la preparación con una carpeta vacía, sin reutilizar los datos del
perfil instalado. Cerrar esa ventana termina solamente sus propios procesos.

## Binary versions during upgrades (2026-09-21)

Windows Installer compares numeric `FileVersion`, not the commit in
`ProductVersion` or the version in `desktopsettings.json`. The DEV rc190
installation log showed `Existing file is of an equal version` for Desktop
and Edge; the UI had updated while both binaries still came from September 11.
Those legacy binaries use `FileVersion=1.0.0.0`.

The existing packaging script now publishes both .NET graphs with
`FileVersion=1.<MSI product version>`; for example rc191 becomes `1.0.1.791`.
The leading `1` preserves compatibility with the legacy file version, and the
remaining components reuse the existing release ordering, including alpha,
beta, rc and stable releases. `AssemblyVersion` remains unchanged. Packaging
checks every Auraly EXE/DLL before signing and rejects a mixed payload.

The transactional `afterInstallExecute` upgrade remains in place, as does the
existing ownership of process shutdown and the SQLite data directory. No
history or returns endpoint is duplicated to accommodate obsolete binaries.
Restoring an older release requires its installer repair or reinstall; publishing
a new release must always use a greater release version.

Reference: [Windows Installer file versioning rules](https://learn.microsoft.com/en-us/windows/win32/msi/file-versioning-rules).

## Process ownership during updates

### Aviso y actualización de la aplicación (2026-10-01)

El actualizador pertenece a toda la aplicación instalada. Un único
`DesktopUpdateProvider` conserva su estado; el icono azul del encabezado consume
ese estado sin consultar por separado. Sólo aparece cuando hay una actualización
o una consulta fallida que el usuario puede reintentar. No se muestra ni consulta
desde el navegador normal. La comprobación se hace una vez al iniciar la sesión
autenticada, sin polling; navegar entre pantallas no vuelve a consultar.
Un reintento explícito de una descarga fallida consulta de nuevo el manifiesto
para usar la versión y hash actuales si el instalador publicado cambió.

El puente nativo devuelve primero una descarga pendiente validada. Si no existe,
la interfaz consulta una vez el manifiesto publicado. Los estados JSON usan los
mismos nombres `type`, `status`, `version`, `progress` y `message` en C# y web.
Los comandos sólo se aceptan desde el origen web local de esa instalación.
Las estructuras de firma respetan exactamente el orden de campos de Windows
([WINTRUST_DATA](https://learn.microsoft.com/en-us/windows/win32/api/wintrust/ns-wintrust-wintrust_data)
y [WINTRUST_FILE_INFO](https://learn.microsoft.com/en-us/windows/win32/api/wintrust/ns-wintrust-wintrust_file_info));
no contienen campos privados adicionales que desplacen `cbStruct`. La regresión
ejerce `WinVerifyTrust` con un archivo sin firma y con el runtime firmado de .NET.

El icono abre una confirmación antes de descargar o instalar. El modal pregunta
si se desea actualizar ahora y advierte que puede tardar unos minutos y que
Auraly se reiniciará al finalizar. `Más tarde` cierra sin enviar comandos ni
volver a consultar; sólo `Actualizar ahora` inicia la actualización completa.
SHA-256 y firma del publicador se verifican antes de guardar la descarga. Al
recibir la descarga verificada, el mismo propietario de interfaz envía el
comando de reinicio existente, ya autorizado por esa confirmación inicial.
Durante descarga, verificación y apertura del instalador el modal permanece abierto.
Si la aplicación se cerró después de guardar la descarga y la instalación no
terminó, al abrirla el icono permite retomarla sin descargarla otra vez. No se
reinicia automáticamente al recuperar ese pendiente: así un fallo del instalador
no impide abrir Auraly ni obliga a repetirlo en cada inicio. Reiniciar verifica
otra vez el archivo y lanza el instalador existente. Si no puede abrirlo, conserva
la descarga y ofrece reintentar. Tras una instalación correcta, una versión igual
o anterior a la instalada deja de ofrecerse y se retira su marcador pendiente.

Las instalaciones anteriores que no interpretaban los avisos requieren instalar
una vez el paquete corregido: su interfaz y puente nativo están empaquetados
localmente. Las siguientes actualizaciones usan este mismo flujo.

La regresión nativa está en `Auraly.Desktop.Tests`; la interfaz, la confirmación, los errores y
la recuperación del aviso se verifican en `desktop-update.spec.ts`. La publicación
continúa usando el instalador firmado y el pipeline de release canónicos.

The desktop launcher assigns its Node.js and POS Edge children to one Windows
Job Object configured with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`. If Windows
Installer must terminate the launcher during an update, Windows also terminates
both local children and releases ports 47830 and 47831 before the new version is
launched. This prevents an older Node.js process from serving stale Next.js
chunks after the package files have been replaced.

At startup, after obtaining the single-instance mutex and before opening either
local port, Desktop also removes a stale process only when its executable path
matches the installed Auraly Node.js or POS Edge binary exactly. This recovers
machines affected before Job Object ownership existed without terminating an
unrelated Node.js or web process.

## Automated verification

- `dotnet build Auraly.Commerce.sln --configuration Release --no-restore`:
  0 errors, 0 warnings.
- Foundation tests: 110 passed.
- POS Edge host tests: 9 passed.
- SQL Server integration tests: 47 passed.
- `npx tsc --noEmit`: passed.
- SQL Database project and DACPAC: built as part of the solution.

## Installed vertical-flow verification

The generated installer was executed successfully with exit code 0. The
installed application opened in Edge application mode and retained its
existing physical SQLite database after the update.

The test performed:

1. Online login and register enrollment for company AURALY, branch AURALY,
   register 01.
2. Automatic local identity and catalog synchronization.
3. Offline catalog lookup with barcode `7700000000001`.
4. Sale confirmation for `VTA01-00000001` / fiscal number `FE1`.
5. Receipt generation.
6. Durable upload to Auraly Server.
7. Fiscal snapshot and CUFE verification.
8. Exactly-once commercial processing.
9. Installer update and process restart.

Post-update local evidence:

- one issued sale;
- one uploaded outbox message;
- one catalog product;
- original fiscal number and CUFE retained.

Post-update SQL Server evidence:

- one sales document;
- one inventory movement;
- one payment;
- one processing receipt;
- one server outbox event;
- `FiscalVerified`;
- `Completed`;
- received CUFE equals calculated CUFE.

The central APIs used for this local demonstration are test services and are
not embedded into each register installer. The installer contains the local
POS runtime and POS Edge, while business processing remains in Auraly Server.

## Servicio de Windows para POS Edge

La implementación registra `AuralyPosEdge` en el MSI junto con Desktop. Windows
inicia el motor existente con su propia cuenta. El servicio es el propietario de
SQLite y de la sincronización del puesto. Desktop mantiene la interfaz y recibe
los avisos por el canal local. [Decisión de escritorio](../decision-aplicacion-escritorio-auraly.md#11-pos-edge-como-servicio-de-windows)

La regresión local pasó 240 casos de Edge, 22 de Desktop y 281 del POS web.
También se verificaron dos escenarios de autorizaciones en navegador y el
arranque de la web empaquetada con respuesta 200 para el inicio de sesión y
sus estilos. Las pruebas del canal local ejercen una tubería de Windows con
permisos reducidos, el retiro de credenciales al desconectar, la entrega de
eventos y el cierre ordenado al solicitar la reconstrucción del host. El
ejecutable Edge empaquetado respondió en 3,2 s en un arranque local aislado,
con estado pendiente de enrolamiento y el canal push apagado. La llamada sin
credencial recibió 401. La validación online del cajón usa
dos lecturas en el caso autorizado y una si falta el permiso.

Se inspeccionó el MSI completo con las tablas de Windows Installer. Contiene
un registro de servicio de inicio automático con la cuenta virtual
`NT SERVICE\AuralyPosEdge`, control de inicio, parada y retiro, una ACL privada
para los datos y el origen `AuralyPosEdge` del registro de Aplicación. WiX
emitió seis avisos ICE60 de metadatos de fuente en los recursos web. La
compilación del MSI terminó con cero errores.
También se ensambló el instalador completo de prueba local, sin firma.

Para consultar el estado en un equipo instalado se usa Servicios de Windows.
El registro de Aplicación recibe eventos con origen `AuralyPosEdge`.

Sigue pendiente la validación con privilegios de instalación en una caja de
DEV. Incluye actualización y reversión del instalador, arranque sin sesión de
Windows, Web PubSub y autorización desde un teléfono, impresión de comandas
con Desktop cerrado y apertura del cajón físico.
