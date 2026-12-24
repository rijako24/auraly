# Decisión: entrada única Web/POS Edge e instalador genérico

**Estado:** decisión vigente del Commerce MVP
**Plataforma local inicial:** Windows
**Principio:** una sola experiencia funcional, dos capacidades de ejecución.

## 1. Decisión

La ruta `/login` es la entrada única tanto para web como para el ejecutable. El usuario no elige entre dos productos ni recibe un instalador preparado para una empresa. `/pos` es el módulo de facturación, no un login alternativo.

- En navegador, Auraly trabaja online contra la API y el motor documental central.
- En una instalación Auraly POS, la misma interfaz usa POS Edge, SQLite, periféricos y sincronización durable para operar sin conexión.
- Ambos modos comparten contratos, permisos, reglas fiscales, numeración y motor contable; no existen dos implementaciones del negocio.

No es técnicamente seguro ni posible que una página web instale silenciosamente ejecutables, servicios, controladores o una base local. Por eso Auraly detecta capacidades: deja vender online y ofrece instalar el modo resistente cuando el usuario autorizado configura su puesto.

## 2. Flujo canónico

### Acceso genérico

1. El usuario abre Auraly y siempre ve el login general. El ejecutable no presupone que el usuario sea cajero ni lo redirige a Facturación por el solo hecho de estar instalado.
2. Si no existe tenant en la URL, el login solicita empresa, usuario y contraseña. El ejemplo de empresa es `@auraly`.
3. Si el enlace contiene el tenant key, por ejemplo `?tenant=@auraly`, el campo empresa aparece resuelto y no se puede editar.
4. Sin enrolamiento, el login siempre valida contra Auraly Server y un fallo de red no se sustituye por una credencial almacenada en el navegador.
5. Con enrolamiento, la misma pantalla valida primero la identidad en el runtime local protegido. Un perfil limitado a Facturación entra allí directamente y el botón superior cierra su sesión local. Si el perfil tiene módulos administrativos y el servidor está conectado, el mismo acceso establece además la sesión web y abre el menú autorizado; si falla ese segundo acceso, informa el error y permite continuar en Facturación local. Sin conexión, conserva Facturación local sin inventar permisos web.
6. Un login online correcto recuerda el tenant key en ese dispositivo. Un intento fallido nunca reemplaza el valor recordado.
7. El tenant key es inmutable después de crear la empresa. La aplicación puede copiar un enlace empresarial, pero no modificar la clave.

La identidad sigue siendo única dentro de un tenant, no globalmente. Correo, nombre de usuario e identificación pueden repetirse en empresas diferentes.

### Preparación del punto de venta

1. La API resuelve las sedes, bodegas y cajas permitidas para el usuario autenticado.
2. El usuario selecciona el contexto operativo.
3. Se elige solamente `Factura electrónica` o `Comprobante de venta`.
4. `Comprobante de venta` entra directamente a vender.
5. `Factura electrónica` abre la configuración fiscal mínima requerida y no habilita la emisión hasta validarla.
6. Dentro de la caja, el selector de documento existente permite cambiar. Si se cambia de comprobante a factura, el mismo diálogo solicita la configuración fiscal faltante.

No se agrega un asistente fiscal paralelo ni estados duplicados.

### Descarga e instalación

Después del login y de conocer el contexto operativo, Auraly comprueba si POS Edge está disponible:

- si está disponible pero no está enrolado, ofrece preparar el equipo mediante una opción explícita y un único botón para continuar;
- si el usuario continúa sin preparar, el escritorio usa el mismo POS online del navegador y POS Edge se limita a periféricos y enrolamiento: no abre Web PubSub, no descarga proyecciones, no inicia sincronizadores y no mantiene outbox operativo;
- si el usuario prepara el equipo, el enrolamiento se convierte en la única fuente de verdad para activar la operación local sincronizada; con el cupo lleno solo puede recuperar una identidad cuya numeración permanezca en la SQLite de esta instalación, y el canje valida transaccionalmente el cupo antes de crear cualquier dispositivo nuevo;
- si no está disponible, muestra una tarjeta de instalación y permite seguir vendiendo online;
- la descarga obtiene de una única API autenticada la versión, URL HTTPS y SHA-256 del instalador publicado;
- el instalador es genérico: no contiene tenant, usuario, contraseña, token, sede ni caja;
- al abrir Auraly, el login determina el tenant y el enrolamiento autorizado asocia el dispositivo con sede, bodega y caja;
- al preparar de nuevo, Edge solo solicita conservar una identidad si la recupera de su paquete protegido o de la numeración en su propia SQLite; valida los consecutivos locales antes de solicitar al servidor que rote la credencial;
- el nombre de máquina y usuario identifica la instalación para soporte. Cada instalación tiene su propia identidad y series. En la topología de la sección 11 hay un único puesto instalado por equipo, compartido por los usuarios autorizados de ese puesto. Un reintento de la misma sesión de enrolamiento puede recuperar el dispositivo ya creado mediante esa sesión y su código;
- una actualización preserva la base SQLite y la identidad protegida del dispositivo.

El instalador inicial es un bundle WiX convencional, muestra una interfaz gráfica
de progreso y no inicia PowerShell oculto. El bundle, el MSI y los ejecutables se
firman con el certificado de publicación; el launcher vuelve a validar el SHA-256
y, cuando hay una huella configurada, la firma Authenticode antes de aceptar una
actualización.

La aplicación instalada consulta la misma metadata autenticada al iniciar y, si
existe una versión superior, presenta un aviso compacto sin descargarla. El usuario
inicia la descarga de forma explícita y ve su progreso. Al terminar puede reiniciar
en ese momento o continuar trabajando; si continúa, la actualización se aplica al
abrir Auraly la próxima vez. La comprobación nunca interrumpe una venta ni acepta
una URL de descarga distinta al endpoint canónico.

El resumen de aprovisionamiento de una empresa usa exactamente la misma fuente del instalador. No existe un segundo endpoint ni una descarga binaria a través del proxy JSON del frontend.

## 3. Responsabilidades

```text
Interfaz React compartida
  ├─ navegador o escritorio no enrolado: API online
  └─ Auraly Desktop enrolado: API local de POS Edge
                         ├─ SQLite y outbox durable
                         ├─ impresión y cajón
                         ├─ identidad offline protegida
                         └─ sincronización push con el servidor

API Auraly
  └─ motor documental
       ├─ operación e inventario
       ├─ fiscal
       └─ contabilidad
```

El navegador no intenta emular capacidades locales. POS Edge no implementa otro motor contable ni accede directamente a SQL Server central.

## 4. Operación online y offline

### Navegador online

- el servidor es autoritativo;
- los borradores y documentos se procesan por la API;
- si se pierde conexión antes de confirmar, la interfaz conserva únicamente lo que el flujo online soporte de manera explícita;
- no se promete continuidad offline sin POS Edge.

### POS instalado

- sin enrolamiento conserva el flujo online: borrador y venta permanecen en la API, no se descargan datos operativos y no existe una conexión push local;
- el usuario puede marcar `Preparar este equipo para trabajar sin conexión` antes de continuar; sin marcarla no se crea enrolamiento ni estado sincronizado;
- el bootstrap consulta el cupo autoritativo y muestra uso/límite; sin permiso la opción queda deshabilitada. Sin cupo solo permite recuperar una identidad con numeración local; el canje vuelve a comprobar la capacidad bajo bloqueo transaccional antes de crear una caja nueva para cubrir carreras entre cajas;
- el catálogo, identidad autorizada, consecutivos y documentos necesarios se guardan localmente;
- una vez completada la preparación, el paso del tiempo no invalida la identidad local ni obliga a contactar al servidor para iniciar sesión; el usuario puede entrar cuantas veces necesite con la credencial protegida descargada;
- una conexión disponible actualiza usuarios, permisos, bloqueos y revocaciones mediante la sincronización de seguridad existente, pero una falla de red no convierte en inválida una preparación durable ya completada;
- el snapshot y los deltas de seguridad son los únicos propietarios de los permisos locales; el lease de traspaso puede refrescar el verificador, pero nunca sustituye, amplía ni reduce una proyección de permisos ya instalada;
- una instalación que proviene de la versión que permitía al lease pisar la proyección marca ese formato como anterior y descarga una sola vez el snapshot completo; después retoma la sincronización incremental por cursor;
- al arrancar POS Edge, inicia la actualización de identidades en segundo plano sin bloquear el login; el submit valida solamente la proyección local ya promovida y nunca espera esa actualización;
- el arranque ejecuta una sola reconciliación acotada; la primera conexión de Web PubSub no la duplica y solo una reconexión posterior solicita un nuevo catch-up por eventos posiblemente perdidos;
- un usuario ausente, una contraseña incorrecta o una proyección local no preparada fallan localmente y nunca disparan sincronización ni consulta de autenticación al servidor;
- el primer usuario con permiso `sales.create` que elige trabajar sin conexión entra a ventas automáticamente cuando termina la descarga inicial, sin un segundo login;
- la identidad local incluye a todos los usuarios activos con permiso `sales.create` para ese negocio, de modo que cualquiera de ellos puede iniciar una sesión local posteriormente;
- una sesión local vigente se recupera al reiniciar la aplicación; el lanzador no la revoca ni obliga a adquirir otra concesión por abrir de nuevo;
- reanudar una sesión de trabajo ya existente no despierta la outbox; únicamente crear una sesión operativa nueva encola y señala su apertura;
- una vez enrolado, el equipo usa siempre el runtime local-first; no existe un archivo ni selector de modo que pueda contradecir el enrolamiento;
- confirmar una venta escribe documento, numeración y outbox en una sola transacción SQLite;
- Pedidos es siempre online y conserva la API de Commerce como propietario: en web usa el cliente JWT existente; en un equipo enrolado `PosEdgeClient` pasa lista, detalle, reclamo, recuperación, guardado, actualización, impresión y facturación por el proxy autenticado de Edge. El proxy no decide reglas ni crea otro pedido; la recuperación hidrata únicamente el borrador SQLite de trabajo con el snapshot autoritativo y el servidor conserva inventario, claims, idempotencia y facturación;
- Al recuperar un pedido en Edge, cada línea conserva el precio y el descuento del pedido. Una línea genérica recupera también su costo y su condición de precio libre. Cambiar su cantidad actualiza el total con el precio unitario que conserva la partida.
- la sincronización es idempotente y llega al mismo motor del servidor;
- Web PubSub notifica cambios; no reemplaza la outbox ni la reconciliación por cursor;
- reiniciar la aplicación no pierde ventas confirmadas ni trabajo durable.

“Siempre local” aplica solamente al puesto instalado. Forzarlo en cualquier navegador crearía una promesa imposible de cumplir y una superficie de seguridad mayor.

## 5. Periféricos

POS Edge descubre y persiste configuración por dispositivo:

- impresora de tirilla, con ancho de 58 u 80 mm;
- impresora de carta;
- apertura de cajón cuando el hardware lo permita;
- futuras balanza y periféricos mediante adaptadores explícitos.

El navegador puede previsualizar o usar el diálogo normal del sistema, pero no imprime silenciosamente. La impresión automática y la apertura de cajón requieren POS Edge.

## 6. Caja y arqueo

Las entradas y salidas de efectivo son movimientos explícitos del turno, con motivo, importe, usuario y hora. Se reflejan en el arqueo y llegan al motor como eventos operativos auditables. La pantalla de caja ofrece botones visibles y atajos `Ctrl+F8` para entrada y `Ctrl+F9` para salida; no se reservan teclas de función solas que puedan interferir con el navegador o el sistema.

## 7. Seguridad

- secretos locales protegidos con mecanismos del sistema operativo;
- POS Edge escucha únicamente en loopback y valida origen/token de sesión local;
- enrolamiento revocable y sujeto al cupo de dispositivos del tenant;
- el tenant y el dispositivo se validan en servidor en cada operación sensible;
- el acceso local depende del enrolamiento durable y de la proyección mínima de identidades protegida por el sistema operativo, no de un lease temporal por login;
- el instalador no confiere permisos ni autoridad;
- el SHA-256 publicado permite comprobar integridad y el artefacto debe firmarse antes de producción.

## 8. Fallos esperados

| Falla | Comportamiento |
|---|---|
| API no disponible en navegador | informa desconexión y no simula una confirmación |
| API no disponible con POS Edge | continúa dentro de la capacidad offline provisionada y deja outbox pendiente |
| POS Edge no está instalado | ofrece descarga y mantiene modo online |
| instalador no publicado | muestra indisponibilidad, sin enlace roto |
| impresora no disponible | conserva documento y permite reintentar/reconfigurar |
| conflicto de enrolamiento o cupo | bloquea el enrolamiento, no la identidad del usuario |
| versión incompatible | exige actualización antes de usar capacidades locales incompatibles |

## 9. Criterios de aceptación

1. Web y ejecutable presentan exactamente el mismo login general; no existe un login separado de cajero.
2. Una instalación no enrolada solo autentica contra el servidor; una instalación enrolada autentica exclusivamente en el runtime local y entra a Facturación sin depender del servidor.
3. El tenant key no se puede editar después de crearlo.
4. El dispositivo recuerda la última empresa solo tras autenticación correcta.
5. El instalador descargado no contiene información del tenant.
6. Navegador y escritorio muestran las mismas opciones autorizadas.
7. Comprobante entra sin configuración fiscal; factura no entra sin fiscalidad válida.
8. POS instalado reinicia y conserva SQLite, enrolamiento y outbox.
9. Impresoras y cajón usan configuración local por dispositivo.
10. Entrada/salida de efectivo afecta el arqueo y su contabilización exactamente una vez.
11. La venta sincronizada produce los mismos efectos operativos, fiscales y contables que la venta online.

## 10. Conclusión

La unificación correcta es una sola entrada, una sola interfaz y un solo motor, no pretender que todos los navegadores sean una instalación local. El navegador entrega acceso inmediato online; el instalador genérico agrega continuidad offline y periféricos después de que el login determine el tenant. Así se evita preconfigurar empresas, duplicar endpoints y mantener dos reglas de negocio.

## 11. POS Edge como servicio de Windows

**Estado de esta sección.** Implementación local. La instalación con privilegios, el hardware y la validación integrada en DEV forman parte del criterio de salida antes del primer enrolamiento productivo.

### Instalación y ciclo de vida

- El instalador WiX firmado incluye siempre Auraly Desktop y registra el ejecutable existente de POS Edge como servicio de inicio automático. Cada equipo tiene un servicio y un puesto instalado. Una caja o un equipo dedicado a comandas usa el mismo instalador y el mismo enrolamiento autorizado. Una vez preparado, el equipo dedicado puede trabajar con la ventana cerrada.
- El administrador de servicios de Windows inicia y detiene el servicio. Al abrir Desktop, consulta su estado y pide a Windows iniciarlo si está detenido. Si se está iniciando, Desktop espera el canal autenticado y la respuesta local de Edge antes de abrir el acceso. Una falla de preparación ofrece reintentar y se registra en el diagnóstico local. El instalador concede a la sesión interactiva solo el permiso adicional de iniciar ese servicio. Abrir, cerrar o reabrir la ventana conserva el único host Edge, el turno y la sincronización existente.
- El servicio inicia desde la ubicación protegida de Auraly en Program Files con una cuenta virtual dedicada de Windows y permisos mínimos. Sus binarios nativos se instalan en el mismo directorio protegido. Antes del enrolamiento ofrece las capacidades locales del modo online instalado y el canje existente. El enrolamiento activa la sincronización y el receptor de comandas. Canje y revocación reconstruyen el host local bajo el mismo ciclo de vida del servicio, con parada y liberación completa del host anterior antes de iniciar el nuevo. La transición es recuperable al reiniciar y no depende de que Desktop esté abierto.
- La recuperación de Windows sirve para fallos del proceso y tiene intentos acotados. Un cierre administrativo, una actualización y una pérdida de internet tienen sus propios resultados y no provocan reinicios repetidos del servicio. La desinstalación detiene y retira el servicio y conserva los datos operativos para una recuperación autorizada.
- DEV y PROD conservan sus instaladores de destino existentes. El servicio usa la configuración del ambiente escrita por el instalador. La identidad enrolada, los archivos locales y las sesiones quedan vinculados a ese ambiente. Un paquete de otro ambiente no reasigna una instalación con estado operativo.

### Identidad y acceso local

- Edge es el único escritor de SQLite, el enrolamiento protegido, los cursores, el outbox y los perfiles de impresión del puesto. Los datos del servicio viven en el directorio de máquina bajo `%ProgramData%\Auraly\PosEdge`, con ACL para la identidad del servicio y los administradores. El anillo de claves usa DPAPI de máquina y queda restringido por esas ACL. El perfil de interfaz y las cookies de WebView2 siguen siendo privados del usuario de Windows.
- Desktop inicia un canal local mediante una tubería con nombre, acceso restringido por Windows y conexiones remotas rechazadas. El escritorio comprueba el proceso registrado como servicio ante Windows. El servicio comprueba la sesión interactiva y el ejecutable instalado antes de entregar una credencial de transporte efímera. La API Edge permanece en loopback, valida origen y credencial y conserva su autenticación de usuario. La credencial deja de autorizar solicitudes al cerrar el canal. Desktop puede restablecerla al completar de nuevo el intercambio autenticado. La posesión de esa credencial no otorga permisos de caja ni acceso a Azure.
- Las acciones del cajero en un puesto enrolado usan su sesión local y la proyección de permisos existente. En un puesto online sin enrolar, el acceso a un periférico sensible se valida con la sesión online ante la API de Auraly. El cajón exige el permiso vigente y el turno activo, mediante las lecturas existentes de acceso al contexto y turno actual. La credencial online se entrega por el canal local protegido para esa validación y no se persiste en el servicio. Abrir el cajón sigue siendo una acción explícita del usuario.
- Cerrar el acceso desde el menú retira también la sesión local de esa ventana. Al abrir Punto de venta con una identidad web diferente de la sesión Edge, la pantalla retira la sesión anterior y vuelve al acceso del equipo antes de habilitar operaciones. Un retorno al panel administrativo conserva el acceso local del equipo enrolado. El acceso exclusivo a la nube se abre explícitamente desde el menú.
- El primer despliegue parte de puestos sin enrolamientos activos. Se conservan los perfiles locales de impresora de instalaciones online anteriores. Al abrir un perfil autorizado por Windows, Desktop puede importar sus preferencias por la API existente de Periféricos. Edge acepta la importación solo antes del enrolamiento y cuando el equipo todavía carece de configuración. Una preferencia ya guardada por el servicio tiene prioridad. Un enrolamiento protegido anterior detiene la apertura de la interfaz y conserva sus archivos para revisión. Los almacenes SQLite de instalaciones anteriores permanecen en su ubicación original.

### Sincronización y comandas

- Un equipo enrolado y habilitado mantiene una única conexión saliente a Azure Web PubSub aunque el POS esté cerrado y el turno inactivo. Negocia con la identidad del dispositivo y recibe los grupos ya autorizados de empresa, sede y equipo. El servicio recibe eventos operativos del equipo. Las notificaciones personales y conexiones de las vistas web o móviles conservan sus canales.
- El socket despierta a los propietarios actuales. Edge aplica los deltas por cursor y publica cambios a Desktop por su API local, con el mismo mecanismo de eventos. La outbox local sincroniza las operaciones ya confirmadas y conserva sus claves de idempotencia. Arranque y primera conexión comparten la preparación inicial. Si el canal abre después de iniciada esa lectura, la recuperación adicional se limita a deltas por cursor. La ventana consulta el estado local vigente al abrir sin pedir otro snapshot ni despertar otra subida.
- La conectividad de Windows y la reanudación del equipo despiertan el recuperador existente. Las conexiones y reconciliaciones tienen un solo intento en vuelo y conservan un presupuesto finito con backoff. Cuando se agota, un cambio de conectividad, una reanudación o la acción existente de reintento abre otro ciclo. Una indisponibilidad de Azure que Windows no detecte puede requerir el reintento explícito después de agotar el presupuesto. La cola y los cursores conservan el punto de recuperación. Una preparación inicial fallida conserva su reintento manual según la [decisión de sincronización](decision-pos-sync-push-sin-polling.md#6-bootstrap-y-facturas-abiertas).
- La recuperación de conectividad adelanta únicamente las ventas pendientes cuyo último intento falló por transporte. La misma cola conserva secuencia, intentos, idempotencia y espera ante límites o fallos HTTP del servidor.
- El receptor de comandas sigue reclamando trabajo de la misma cola por tenant y dispositivo mediante el contrato actual. Reclama con enrolamiento y perfil físico activo y recupera pendientes al conectar. Usa la misma exclusión y los mismos estados de impresión. La aceptación por la cola de Windows registra entrega al sistema de impresión. Un resultado incierto se revisa antes de solicitar copia. Dos equipos pueden atender estaciones distintas con la asignación actual.
- El servicio envía la comanda térmica por el adaptador RAW a una cola de Windows visible y accesible para la cuenta del servicio. Al configurar la estación se verifica ese acceso. Si la cola deja de estar disponible, el diagnóstico señala el perfil afectado para corregirlo. La impresión gráfica de facturas usa `AuralyRenderedPrintRunner` en la sesión interactiva de Desktop, que también abre las vistas previas y los diálogos. Edge prepara el documento con la plantilla canónica y lo entrega a la sesión que lo solicitó por el mismo canal local protegido. Si esa sesión se cierra, la impresión interactiva devuelve un error y el documento confirmado sigue disponible para reimpresión. El lector de códigos que funciona como teclado conserva su entrada por la interfaz.

### Autorizaciones y comandas en pantalla

- La operación protegida abre el diálogo existente del POS. El supervisor puede autorizar allí con su credencial a través de la validación vigente. Sin internet, la autorización local conserva los permisos y límites ya provisionados. La decisión remota se obtiene del servidor cuando hay conectividad.
- En una caja enrolada, el servicio recibe `Approvals` por su grupo autorizado y emite el aviso mediante `PosUiStateSignal` y `/edge/v1/events`. El diálogo que ya está abierto consulta solo la solicitud que espera y vincula la decisión al mismo identificador de operación y turno. La entrega Web Push al supervisor y su pantalla de aprobación conservan su canal y sus permisos. El POS online sin enrolar conserva su suscripción web actual. [Regresión histórica de autorizaciones](implementation/pos-push-synchronization-evidence.md#incidente-de-aprobaciones-en-caja-enrolada-2026-09-24)
- La vista previa de cierre de Edge comunica el permiso requerido para el usuario y turno actuales. El diálogo solicita ese permiso y el cierre usa la autorización vinculada a la vista previa. Las solicitudes pendientes idénticas comparten un identificador, y la entrega Web Push usa una sola suscripción por destino y una etiqueta por solicitud.
- Al confirmar el cierre, Edge registra el arqueo y termina el turno antes de intentar la impresión. En ese momento señala la cola local existente para enviar el cierre al servidor, sin esperar otro turno ni la tirilla. Si falla la impresora, la respuesta del cierre incluye el comprobante ya renderizado para abrir el diálogo de impresión. La interfaz completa la salida del turno con esa respuesta y el comprobante queda disponible para reimpresión en Cierres de caja.
- En la impresión térmica directa de la factura electrónica y del cierre, Desktop usa el menor ancho entre el área informada por el controlador y la capacidad compatible de 512 puntos para rollos de 80 mm o 384 puntos para los de 58 mm. Aplica el límite al rasterizar la plantilla existente y conserva las proporciones de la tirilla. Para la factura por navegador, la plantilla de tirilla ajusta el ancho al área disponible al imprimir.
- Para el QR de la factura electrónica térmica directa, Desktop usa al menos cuatro puntos sólidos por módulo cuando cabe el símbolo completo, incluida su zona blanca. Conserva los datos fiscales originales del símbolo.
- El renderizador compartido de tirillas conserva un solo QR en caja preparada, aplicación sin enrolar y navegador. Para enlaces oficiales cuyo parámetro coincide con el CUFE de la factura, usa el enlace como URL del QR y guarda los campos fiscales completos en un fragmento reversible. Así la cámara abre la consulta sin enviar esos campos al portal. Este QR usa corrección M para ocupar menos espacio con módulos sólidos. El snapshot fiscal, su QR de origen y los formatos distintos de tirilla conservan su codificación.
- Al convertir la factura electrónica directa a blanco y negro, Desktop usa el nivel medio de luminancia para conservar el peso de los trazos y mantiene visibles el logo y los separadores. La plantilla y sus estilos tipográficos se conservan.
- Si se interrumpe el canal local mientras el diálogo está abierto, Desktop restablece su credencial de transporte cuando corresponda y recupera el estado de la misma solicitud al reconectar. Cada solicitud tiene una lectura en vuelo. Una señal recibida durante esa lectura deja una reconciliación pendiente y agrupa las señales adicionales. La decisión vigente se refleja sin recargar la página. Una aprobación se consume una sola vez. Un rechazo o un vencimiento se muestra sin ejecutar la operación.
- La vista de comandas de cocina o barra conserva su suscripción web autorizada. Al llegar o cambiar una comanda se actualiza la página visible y se conservan sus filtros. La recuperación al reconectar usa la lectura existente. La pantalla y el receptor físico responden a sus avisos respectivos, con la misma identidad de comanda y sin sondeo periódico. [Diseño de comandas](implementation/restaurant-pos-design.md#8-estaciones-comandas-push-e-impresión)

### Actualización y diagnóstico

- La sincronización de datos funciona en segundo plano. La actualización del software sigue usando el aviso, la descarga explícita, la firma y el hash del instalador vigente. En un equipo dedicado se usa el mismo instalador durante mantenimiento. WiX detiene el servicio y espera su salida antes de reemplazar binarios. La actualización mayor quita el componente anterior del ejecutable dentro de la transacción, antes de instalar su nuevo componente con registro de servicio. Desktop y Edge se actualizan en la misma operación y verifican su compatibilidad antes de usar el canal local. Si falla la actualización antes de que el nuevo runtime escriba, el rollback debe restaurar la pareja anterior. Después de admitir operaciones con el nuevo runtime, se recupera con un paquete compatible que conserve el almacén activo y sus confirmaciones.
- El estado actual de Edge distingue servicio no disponible, puesto pendiente de enrolar, conectividad a la API y estado del canal en tiempo real. Un corte de Web PubSub por sí solo no equivale a pérdida de acceso a la API. El estado del proceso aparece en Servicios de Windows. Las fallas se consultan en el diagnóstico existente y en el registro de Aplicación de Windows con origen `AuralyPosEdge`.
- El mismo ejecutable firmado abre el indicador de Windows al abrir Auraly y en los siguientes inicios de sesión de Windows. El servicio sigue siendo dueño de la conexión. El indicador se autentica por la tubería existente con una credencial de alcance limitado al estado del servicio y al reintento de conexión. Usa el mismo stream local y solo recibe cambios del servicio, sin datos del cajero ni consultas de inventario. El reintento despierta el recuperador existente. **Salir de Auraly** pide el cierre normal de Desktop en la misma sesión de Windows y retira el indicador. Edge sigue atendiendo la sincronización y las comandas.

### Evidencia que debe pasar antes de habilitar el servicio

| Escenario | Resultado verificable |
| --- | --- |
| Instalación y reinicio de Windows sin sesión abierta | El servicio arranca. Sin enrolar abre cero conexiones a Web PubSub. Una vez enrolado sincroniza con Desktop cerrado e imprime una comanda física en la cola asignada. |
| Caja online instalada sin enrolar | Vende por la API online y conserva la configuración de tirilla. El cajón abre con `Alt+C` cuando el usuario tiene permiso y turno. Una petición local sin autorización vigente se rechaza. |
| Apertura, cierre y reapertura de Desktop | El proceso Edge sigue siendo el mismo y mantiene una única conexión de dispositivo. Abrir Desktop no crea turno, segundo escritor, snapshot ni conexión duplicada. Se verifican login offline y la proyección de permisos. |
| Servicio detenido antes de abrir Desktop | Un usuario interactivo puede iniciar Edge con un solo comando al administrador de servicios y entrar con el contexto offline preparado. Si Windows no puede levantarlo, se muestra el estado del servicio y se puede reintentar. |
| Salir desde el indicador | Se cierran Desktop y el indicador y se liberan sus instancias. El siguiente inicio reutiliza el servicio, el puesto y el turno. |
| Autorización local en el POS | Una acción protegida muestra un solo diálogo. Una credencial autorizada permite completar la operación en línea y, para una acción habilitada en offline, sin internet. Una credencial inválida o sin permiso deja la operación sin ejecutar. |
| Autorización remota con el POS abierto | El supervisor recibe la notificación en su teléfono con la app de aprobación en segundo plano y toma la decisión. El diálogo de la caja refleja la decisión sin recargar. Se repite la prueba con eventos duplicados, un aviso durante una lectura y una desconexión del canal local. Aprobación, rechazo y vencimiento tienen el resultado esperado y la operación se ejecuta como máximo una vez. |
| Comandas visibles en cocina o barra | Una comanda nueva y sus cambios aparecen en la pantalla abierta sin refresco manual y sin perder filtros. Al recuperar la conexión, la vista se pone al día. Una tableta adicional y una señal duplicada no provocan otra impresión. |
| Internet caído, suspensión y regreso | Un puesto preparado conserva su capacidad offline. Al recibir la señal de regreso recupera deltas, vende y sincroniza pendientes con su efecto único. Se comprueba también el caso de pérdida prolongada de Web PubSub con internet disponible y reintento manual. |
| Servicios interrumpidos durante una venta o impresión | Se verifican recuperación de SQLite, outbox, series y numeración. Se comprueba que una comanda reclamada no se imprime automáticamente otra vez tras un resultado incierto y que la salida gráfica conserva destino y formato. |
| Seguridad y cambio de estado del equipo | Se rechazan conexión remota, sesión de otro usuario, origen inválido y credencial local vencida. Una revocación aplicada retira los permisos correspondientes. El puesto se mantiene aislado por ambiente y sede. Revocar el dispositivo detiene sincronización e impresión asignada aunque Desktop esté cerrado. |
| Actualización, fallo a mitad de instalación y desinstalación | Una actualización o su reversión deja un único servicio operativo con una versión compatible. Al desinstalar, el servicio deja de estar registrado. Se conservan datos durables y perfiles. Las descargas, firmas y actualización explícita siguen entrando por el flujo actual. |
| Rendimiento | Medir arranque, disponibilidad de interfaz y tiempo hasta entrega al sistema de impresión con la misma carga que la base DEV. La apertura de la interfaz no aumenta conexiones ni lecturas de sincronización. Un puesto inactivo no consulta periódicamente y una invalidación agrupada usa el mismo cursor y lote que hoy. |

La implementación se apoya en la documentación de la plataforma. [Servicios Windows en .NET](https://learn.microsoft.com/en-us/dotnet/core/extensions/windows-service) · [Seguridad de tuberías con nombre](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipe-security-and-access-rights) · [Sesiones interactivas de Windows](https://learn.microsoft.com/en-us/windows/win32/services/interactive-services) · [Señales de conectividad de Windows](https://learn.microsoft.com/en-us/windows/win32/api/netlistmgr/nf-netlistmgr-inetworklistmanagerevents-connectivitychanged) · [Autorización de Web PubSub](https://learn.microsoft.com/en-us/azure/azure-web-pubsub/concept-client-protocols)
