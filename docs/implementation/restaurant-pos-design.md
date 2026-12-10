# POS para restaurantes y bares

Fecha de consolidación: 2026-09-10. Revisión de seguridad productiva: 2026-10-08. La implementación se valida por sus contratos, pruebas y estado de despliegue del commit correspondiente; las verificaciones históricas de este documento no acreditan un despliegue nuevo.

Este documento sustituye las versiones anteriores de la propuesta gastronómica. Cada regla tiene una sección propietaria y conserva los propietarios canónicos de Auraly. La revisión de octubre reemplaza los supuestos de septiembre sobre alcance de maestros, recetas, devoluciones y configuración del POS en tenants productivos. Las pruebas sobre hardware y datos reales son condiciones de aceptación de la implementación; el diseño por sí solo no demuestra ausencia de regresiones.

## 1. Alcance y fronteras

Restaurante y bar es una nueva presentación táctil de ventas, con su propia captura online por mesas. Reutiliza catálogo, precios, impuestos, pagos, factura, inventario, contabilidad y consultas existentes.

**Frontera acordada:** borrador gastronómico completamente nuevo e independiente del borrador normal. La caja local, su preparación, enrolamiento, SQLite, sesión y formato actual de envío permanecen iguales. No se modifica SalesDrafts, su unicidad por WorkSession, su ciclo ni OnlineSalesCheckoutReceipts para alojar mesas. No se agrega ServiceOpen ni una entidad de visita/atención que duplique el borrador.

El endpoint de facturación admite únicamente estos metadatos adicionales opcionales: **TableId en encabezado; AddedByUserId y AddedAt por detalle**, todos nullable y omitibles. AddedByUserId identifica al usuario que incorporó el producto, sin atarlo al rol Mesero. AddedAt es la hora servidor de esa incorporación, no la emisión ni la persistencia posterior de la factura. SalesDocumentLines y PosSaleLineContract revisados no tienen actualmente ese timestamp: se agrega nullable. La ausencia de los campos conserva el contrato normal. Los IDs internos de origen, ronda, aprobación, receta y auditoría se resuelven en servidor desde la captura gastronómica; no se añaden al payload público de facturación. §6 define el enlace y la idempotencia.

**Estado de implementación:** los tres campos nullable ya están en contrato y tablas, con omisión al serializar nulos para conservar el hash de ventas existentes. La entrada directa online y Edge rechaza metadatos de mesa enviados por el cliente; el servicio de emisión preparada será su único origen. La persistencia comprueba mesa por sede y autor por tenant. Estos campos por sí solos no habilitan facturación gastronómica: falta el intento durable, su validación de procedencia y la descarga de receta de §6–§7.

V1 incluye editor del restaurante, mesas/cuentas, rol Mesero y permisos, tablets y puestos compartidos, una/dos pantallas, ingredientes/recetas, producción mínima en un paso, inventario excluyente, comandas virtuales/físicas, push/sonido, precuenta, factura, cancelación con pérdida, auditoría y menú digital público por QR.

Fuera de V1: huella, restaurante offline, varias cuentas simultáneas por mesa, fusionar cuentas, dividir una mesa en varias facturas, reservas de fecha/hora, lista de espera, autopedido QR, nuevos domicilios, preautorización de tarjeta, órdenes con etapas, capacidad de planta y fabricación multinivel. La ampliación de octubre incorpora subrecetas de ingredientes inventariables, sugeridos de compra y producción por día comparable, y liquidación de propinas; no cambia el motor de recepción de compras ni convierte una preparación multinivel en una sola operación de inventario. Se conservan los medios de pago combinados y pedidos comerciales soportados por Auraly.

La sede RestaurantBar puede configurar una propina sugerida de 0 % a 10 %. Con un porcentaje configurado mayor que 0 %, la precuenta abre directamente con la propina voluntaria sugerida. Con 0 %, imprime únicamente el total del consumo. La pantalla Cobrar mesa siempre permite registrar el importe realmente recibido y su medio de pago, incluso si la sugerencia está en 0 %, separado de la distribución de productos. El valor fiscal de la venta conserva únicamente el consumo; la copia impresa de restaurante discrimina el subtotal de consumo, la propina voluntaria y el total recibido, sin incluir la propina en las bases o impuestos de la venta. El cierre de sesión incorpora la propina recibida como movimiento distinto de ventas. El documento de la proyección de ventas conserva la propina en una columna separada y deja intactos venta neta, impuestos y utilidad. Los formatos de restaurante usan identidad de plantilla propia para tirilla, media carta, oficio y carta, tanto para factura como para comprobante.

La planeación de restaurante conserva la orden de compra existente: al solicitar el sugerido se comparan los próximos viernes con viernes históricos, sábados con sábados y así por cada día de la semana, usando hasta ocho fechas comparables en una ventana de 56 días anteriores al inicio o a hoy si se planea una fecha futura. Las recetas activas forman un grafo sin ciclos. La demanda de platos se propaga a preparaciones inventariables y materias primas, descontando saldos y pedidos en camino antes de proponer compra; los nodos elaborados muestran cantidad por producir y no se montan automáticamente como compra. Sin historial comparable completo se informa la falta de datos y la cantidad queda a criterio del usuario. La recepción de compras conserva contratos, documentos y procesamiento existentes. Producción usa la operación de inventario actual: muestra cantidades requeridas, existencias y faltantes, puede imprimir hoja de trabajo y rechaza cualquier insuficiencia incluso si la bodega permite ventas con saldo negativo. Cada subreceta se produce como operación propia antes del plato que la consume.

El cobro precarga la propina sugerida de los productos seleccionados y permite ajustarla hasta cero. Con un solo medio de consumo, el cobro reutiliza la misma forma y evidencia para la propina. Con un solo medio, la casilla «Pagar propina con otro medio» abre un único listado de formas de pago. Con varios, el mismo selector aparece directamente sin casilla y exige elegir un cobro de consumo o indicar un medio por separado. Para tarjeta o transferencia abre el mismo diálogo de evidencia que usa el consumo, con acceso para volver a editar los datos. El consumo y la propina separada usan el mismo catálogo de formas de pago, con búsqueda por nombre o código. El efectivo separado se considera exacto hasta que el cajero indica cuánto recibió para dar cambio. Cada cobro parcial prepara su propia sugerencia. El pago actual incluye el consumo seleccionado con su ajuste y la propina indicada. El importe registrado en el medio compartido debe cubrir su parte del consumo y la propina antes de permitir cobrar. Editar la propina no aumenta el importe que el cajero ya registró. Al desmarcar la casilla se ocultan y descartan la forma y los datos del pago separado. «Pagado» incluye las propinas recibidas, «Por cobrar» incluye la propina del cobro pendiente y el total de la mesa suma ambos valores. Las propinas conservan su registro independiente. El estado inferior muestra el saldo o cambio; la selección de la forma queda junto al valor de la propina.

El consumo reutiliza los botones de tipo de pago, la decisión de agregar o reemplazar un medio y los diálogos de tarjeta y transferencia de Venta directa. Si falta saldo, elegir un tipo agrega el importe pendiente. Si el monto está cubierto, cambia el tipo del renglón activo. Se conserva una sola línea de efectivo. En el diálogo se elige una forma del tipo seleccionado y se registra su evidencia. Se puede reabrir desde el renglón para editarla. El guardado de cobros parciales, los decimales y el documento único siguen bajo el flujo de restaurante.

Las propinas cobradas se registran aparte como efectivo/banco contra `RestaurantTipsPayable`, sin mezclarlas con ingreso ni base fiscal. Su reparto debe provenir del acuerdo de los trabajadores; sin acuerdo aplica reparto equitativo entre participantes de la cadena de servicio. La administración registra la regla usada y la referencia de un acuerdo existente, sin definir porcentajes unilateralmente. La liquidación selecciona hasta 100 cobros pendientes completos, asigna trabajadores activos, conserva cada captura y cada destinatario en tablas relacionales y rechaza repetir o anular una propina ya entregada. La entrega debita `RestaurantTipsPayable` y acredita efectivo o banco a través del motor contable existente; es una salida central separada del cierre de la caja que recibió la propina. El saldo pendiente se calcula desde capturas vigentes sin liquidación, sin integrar la propina al salario. Véase [Ley 1935 de 2018](https://www1.funcionpublica.gov.co/eva/gestornormativo/norma.php?i=87873).

### Vocabulario único

El corte al catálogo nativo ejecuta primero
`20261116_PreflightRestaurantNativePayments.sql`. Las mesas abiertas con cobros
capturados sin identidad de forma deben terminarse o revertirse mediante los
comandos normales de la versión anterior antes de actualizar. El preflight sólo
consulta y bloquea; no asigna formas por inferencia, convierte cobros ni modifica
mesas facturadas. Las capturas nativas y los históricos cerrados no bloquean.

| Concepto | Significado |
| --- | --- |
| Salón | Área física: interior, terraza, piso. |
| Mesa | Lugar identificado con una sola cuenta abierta. Un puesto de barra numerado puede modelarse como mesa. |
| Cuenta / borrador de restaurante | El mismo pedido temporal que acumula consumos hasta facturar o cancelar. |
| Origen | Identidad permanente de ese ciclo para auditoría y vínculos; no contiene otro carrito. |
| Ronda | Envío confirmado de cantidades nuevas o correcciones referenciadas. |
| Estación | Destino de preparación o retiro, diferente de salón, bodega y computador. |
| Configuración de comanda | Recepción/salida de una estación: virtual, física o ambas. |
| Comanda | Instancia por ronda y estación; tarjeta y tirilla representan el mismo trabajo. |
| Precuenta | Presentación revisable del consumo. No es factura ni pago. |
| Usuario conectado | Usuario que inició sesión con su usuario y contraseña. Su sesión de trabajo conserva el funcionamiento actual; sus permisos determinan si atiende pedidos o ejerce como cajero. |
| Cajero | Usuario conectado autorizado para recibir el pago y emitir la factura mediante el flujo actual de caja. |
| Mesero de la intervención | Persona que toma el pedido: verificada por login personal o, si la sede lo exige, por clave principal/secundaria en el puesto compartido; en sede sin clave, declarada por selección del usuario conectado. No sustituye al usuario conectado. |
| Mesero | Rol comercial de Terceros y rol de acceso de atención asignado manualmente al usuario vinculado; permite tomar pedidos, sin permisos de facturación ni caja. |

## 2. Propietarios y base existente

Aplican [estándares](../estandares-de-ingenieria.md), [invariantes](../invariantes-arquitectonicas-auraly.md), [mapa](../mapa-motores-flujos-y-extensiones.md) y [cuatro motores](../decision-cuatro-motores-operacion-contabilidad-fiscal-reporting.md). La última decisión prevalece sobre textos anteriores: el motor operacional procesa efectos físicos; finanzas, fiscal y reporting tienen sus propietarios.

| Capacidad | Propietario y extensión |
| --- | --- |
| Presentación POS | Comandos/adaptadores/diálogos compartidos de PosClient; nueva vista, sin copiar reglas de la página normal. |
| Plano, mesas, captura y preparación | Sales, con persistencia gastronómica propia y casos de uso autorizados. |
| Menú, ingrediente y receta | Catalog, sobre Products, ProductImages y merchandising existentes, con maestros por tenant y configuración operativa por sede cuando corresponda. |
| Persona/Mesero | Parties; rol especializado compartido por tenant, sin habilitación adicional por sede. |
| Usuarios y permisos | Identity/Authorization, credencial secundaria y aprobaciones actuales ampliadas por propósito. |
| Negocio, bodega, jornada | Organization/WorkSessions actuales. |
| Emisión | Endpoint vigente y ReceivePosSaleService; no otro emisor, numerador o calculador. |
| Inventario y costo | DocumentProcessingEngine/handlers → SqlInventoryLedgerWriter → InventoryValuationCalculator. Operaciones dedicadas reutilizan SqlInventoryOperationProcessor. |
| Dinero, cartera y asientos | AccountingProcessingCoordinator y SqlAccountingPostingProcessor. |
| Facturas/notas electrónicas | FiscalProcessingCoordinator y sus snapshots/adaptadores. |
| Auditoría | Infraestructura AuditLogs existente, con eventos de negocio transaccionales. |
| Push | Streams, gateway y dispatcher/outbox POS existentes. |
| Impresión | Perfiles, PosPrintTemplateCatalog y adaptadores actuales. |
| Reportes | Reporting y consultas operativas paginadas; no otro consolidado de ventas. |

Hallazgos revisados: SalesDrafts exige usuario/sesión y exclusividad Active por WorkSession; LockDraftAsync filtra por usuario. OnlineSalesCheckoutReceipts tiene FKs al draft normal y al siguiente. SaveProductRequest incluye ManageInventory; falta Es ingrediente. Parties aún no enumera Mesero. Las aprobaciones actuales no equivalen a login de meseros. El stream de preparación, receta, autoría y recepción automática de comandas necesitan extensión. Ninguna de estas brechas se declara implementada por existir una maqueta.

Autoridad actual de alcance: [maestros comerciales del tenant](tenant-owned-commerce-masters.md) y esquema desplegable. Products, categorías, imágenes, Parties y roles comerciales se identifican por TenantId; ProductPrices, bodegas, estaciones, mesas y operaciones se resuelven por BusinessId. La decisión anterior de Parties que hablaba de roles por negocio se interpreta según esa migración posterior: Mesero pertenece al tenant, sin otra asignación o habilitación comercial por sede. El usuario vinculado conserva su acceso y permisos por el sistema existente de Identity/Authorization; esta especialización no altera su alcance.

La nueva lógica gastronómica se integra del lado servidor. La ampliación de inventario/contabilidad sí necesita desarrollo en esos propietarios: que el payload cambie poco no significa que el backend solo necesite añadir columnas. El enrolamiento local permanece disponible y sus contratos de preparación/enrolamiento no cambian. El catálogo local recibe `IsIngredient` y la caja filtra ese dato al buscar, escanear o agregar (§7).

### Frontera de compatibilidad comprobable

La mayoría de datos gastronómicos será nueva, pero no se afirma que solo cambien las tablas de factura en toda la solución: también se extienden clasificación/configuración de productos, auditoría, permisos y contratos propietarios de receta/pérdida/impresión. La captura normal y la caja local conservan su comportamiento. Las extensiones compartidas tienen defaults compatibles y solo aplican efectos gastronómicos con origen servidor validado; TableId por sí solo no activa receta, autorización ni tratamiento contable.

Hallazgo de código: PosSaleContractSerializer.Hash calcula SHA-256 del JSON serializado y ReceivePosSaleService lo compara con el recibo previo. Agregar propiedades nullable sin omitirlas puede alterar la huella de solicitudes antiguas. En los tres campos nuevos usar omisión individual cuando son nulos (JsonIgnoreCondition.WhenWritingNull), sin cambiar opciones globales, orden/nombres de campos existentes ni algoritmo de hash. Se exige conservar exactamente serialización y hash de fixtures históricos, verificar omitido frente a null explícito y recuperar reintentos previos al despliegue; no regenerar las huellas esperadas para ocultar una regresión. Los valores gastronómicos presentes sí forman parte de la huella.

Migración aditiva, sin backfill de autores/mesas inventados, defaults obligatorios en los metadatos de factura ni borrado en cascada hacia ventas. La configuración de modo POS sí se inicializa explícitamente como Venta directa según §3. Consultas e impresos admiten metadatos ausentes, sin INNER JOIN que elimine facturas normales. Validar despliegue y bloqueos sobre un volumen representativo, contratos anteriores, operación normal con sedes en ambos modos y convivencia de clientes antiguos/nuevos. La seguridad de diseño permite implementar con riesgo acotado; ausencia de regresiones requiere evidencia sobre la implementación, no se certifica con esta maqueta.

La única decisión por sede es **Modo de punto de venta: Venta directa / Tiendas / Restaurante y bar**. **Todas las sedes de todos los tenants actuales se migran a Venta directa**, porque actualmente no hay restaurantes. No existe activación adicional, estado de módulo desactivado, flag ni entitlement gastronómico nuevo. El modo y los permisos se validan en servidor antes de abrir cuentas de mesa o emitir efectos gastronómicos; ocultar navegación no concede aislamiento. Cambiar el modo no altera la elegibilidad de productos ni documentos históricos de otras sedes. Los trabajos aceptados se completan con su versión congelada aunque la sede vuelva a Venta directa. Las migraciones no publican cartas, cambian productos existentes, asignan permisos de mesero ni alteran la ruta normal; seeds idempotentes tampoco lo hacen. El despliegue debe completar compatibilidad de lectores y procesadores antes de permitir guardar Restaurante y bar, conforme a §12; es una condición técnica de publicación, no un paso de activación para el negocio.

## 3. Pantalla de venta y operaciones

### Entrada al punto de venta y modo de la sede

**Decisión:** configurar en Crear/Editar sede → Punto de venta el campo **Modo de punto de venta**, con opciones **Venta directa** (pantalla actual), **Tiendas** (presentación visual del mismo borrador de venta directa) y **Restaurante y bar** (Mesas y toma de pedidos). Pertenece a Organization por `BusinessId`; no clasifica todo el tenant, no depende del nombre/actividad económica de la sede y no se guarda como preferencia de usuario o navegador. Un tenant puede tener sedes con modos distintos. Configuración → Restaurante muestra/enlaza esta misma decisión; no mantiene otro selector independiente ni un segundo booleano de habilitación que pueda contradecirla.

La migración inicial asigna explícitamente **Venta directa a todas las sedes existentes de todos los tenants**. Venta directa también es el valor predeterminado al crear una sede o recibir una creación desde un cliente anterior que omita el campo. La migración/seed es idempotente: una nueva ejecución no sobrescribe una elección posterior de Restaurante y bar. Al actualizar una sede, omitir el campo conserva el modo vigente. Un administrador con permiso de configuración elige cualquiera de los dos modos al crear o editar la sede; guardar Restaurante y bar basta para que Punto de venta abra esa pantalla. No hay botón Activar ni aprobación comercial adicional. No exige haber dibujado el salón y, sin mesas, abre el estado inicial de §3 para configurarlas. Tener acceso a la pantalla no permite enviar pedidos con configuración incompleta.

El menú conserva un único acceso **Punto de venta** y su entrada `/pos`. En acceso online desde el panel se toma la sede activa del selector superior y se abre directamente su modo; en la preparación del POS solo se elige la bodega de esa sede. Si se abre el POS sin un contexto de sede vigente, el arranque existente permite recuperarlo sin afectar el ingreso directo o la caja local enrolada. Venta directa abre la vista actual; Restaurante y bar abre Mesas al 100%, con plano publicado o lista predeterminada. La pantalla identifica siempre sede y modo activo. Cambiar de sede se hace en el selector superior antes de entrar al POS; conserva los borradores en su propietario y no traslada cuentas, productos, caja ni autorizaciones de una sede a otra.

Cada sede abre únicamente la pantalla de su modo configurado. Restaurante y bar no muestra una acción de Venta directa, y Venta directa no muestra una acción de Volver a mesas. La selección superior vuelve a resolver el modo y los permisos sin convertir cuentas de mesa en borradores normales. La caja local mantiene exclusivamente su sede enrolada. En esta etapa no se añade una nueva lista de sedes permitidas por usuario; se mantiene el alcance actual. Identificarse con la clave secundaria de mesero solo para tomar pedidos no concede acceso financiero.

El rol de acceso Mesero permite entrar al POS gastronómico con permiso de atención, **sin exigir ni conceder `sales.create`**. Puede abrir la cuenta de mesa tras identificarse, agregar productos, ajustar pendientes, enviar comandas e imprimir la precuenta conforme a §5; el cajero recibe el pago y factura. `restaurant.tables.open_without_waiter` es un permiso independiente para abrir una mesa directamente con el usuario conectado y agregar productos a su nombre cuando la sede no exige clave de mesero; se asigna de forma predeterminada a Cajero, Supervisor, Administrativo y Administrador únicamente en tenants con una sede restaurante. No concede facturación: el botón y el cobro siguen exigiendo `sales.create` y sesión de trabajo. En la vista de atención del mesero no se muestran Facturar, medios de pago, Venta directa ni operaciones de caja, y el servidor rechaza esas acciones si el usuario solo tiene permisos de Mesero. URL directa, menú, arranque tras login y servidor aplican la misma resolución de contexto y autorización. Un usuario sin acceso al modo configurado recibe una explicación de permisos, sin abrir automáticamente otra pantalla. La condición pública actual de `/pos` para entrada Edge no autoriza las APIs gastronómicas.

Cambiar de Restaurante y bar a Venta directa sigue §12: impide nuevas aperturas gastronómicas, conserva configuración/historial y deja accesibles las cuentas pendientes desde Cuentas para terminarlas con permisos y versión compatibles. No se transforman ni abandonan mesas por cambiar el modo. Las superficies ya abiertas reciben el cambio por el mecanismo push existente; no cambian de carrito durante una captura y el servidor revalida cada acción. El modo de pantalla nunca basta para autorizar una operación.

**Integración mínima:** resolver modo y permisos desde el contexto/bootstrap online canónico antes de montar la vista operativa. La página actual mezcla selección de contexto, arranque online y Edge; no debe inicializarse el draft normal o la jornada financiera del mesero para luego redirigir a restaurante. Extender el contrato de contexto existente, con un solo propietario de carga, sin consulta por sede/producto ni polling y sin montar ambas vistas ocultas. La entrada a una caja local enrolada/preparada sigue su flujo actual y no consulta ni aplica este selector online; la compatibilidad de ingredientes conserva las restricciones de §7. No se cambia el endpoint público de emisión por esta decisión.

### Composición

**Distribución final acordada: dos pasos.** Primero, **Mesas** ocupa el **100% del área de trabajo**, con salones, estados y selección de mesa; todavía no se muestran productos ni cuentas. Si hay plano publicado, abre su representación visual; si no lo hay, muestra por defecto **todas las mesas activas creadas** en tarjetas/lista táctil con número, salón si existe y estado, sin exigir dibujar ni publicar un plano. La vista Lista también queda disponible cuando hay plano. Tocar mesa identifica/autoriza según §5 antes de devolver su borrador. Al aprobar, Mesas deja lugar a la toma de pedido: **cuenta a la izquierda, aproximadamente 30%; categorías y productos con imágenes a la derecha, aproximadamente 70%**. Cabecera compacta; primera categoría disponible abierta, cuadrícula táctil y cuenta visibles simultáneamente. Cuenta muestra mesa, mesero responsable, actor actual, cajero/contexto financiero y total; tablet de mesero sin cajero asignado indica Pendiente de caja, sin atribuir uno ficticio.

Volver a Mesas recupera la representación disponible y conserva lo confirmado de la cuenta. Tras confirmar la factura, vuelve allí con el salón/filtro anterior y actualiza la mesa según el ciclo de §6; un resultado de emisión incierto permanece identificado como tal hasta conciliarse. La factura no abre automáticamente una cuenta nueva ni marca la mesa libre si los clientes siguen allí. En puesto compartido termina la intervención del mesero; al volver a abrir, se identifica de nuevo salvo que el usuario conectado tenga `restaurant.tables.open_without_waiter` y la sede no exija clave, en cuyo caso toca la mesa y entra directamente con su identidad. No cambia la sesión financiera. Cancelar o fallar autenticación conserva Mesas, sin abrir/asignar mesa ni mostrar su detalle. La proporción 70/30 es objetivo de escritorio, no un ancho rígido: la cuenta conserva espacio para nombres, importes y controles táctiles; si no caben, se usa navegación móvil.

Cabecera: negocio/bodega, usuario/contexto efectivo, conexión y accesos Venta, Mesas, Cuentas, Comandas, Operaciones y Configuración según permisos. Mesas permite buscar por número/nombre, filtrar por salón/estado y alternar Plano/Lista cuando exista plano; las mesas activas aún sin ubicación publicada aparecen en **Sin ubicar**, nunca desaparecen del servicio. Salón filtra mesas, categoría/línea filtra productos, estación enruta comanda y bodega determina stock. Cambiar una dimensión no cambia implícitamente otra.

Mosaicos con nombre, fotografía propia, precio y marcas de modificadores/agotado; icono predeterminado de producto cuando falte la foto o no se pueda cargar, usando la biblioteca de iconos vigente y una superficie legible en ambos temas. La ausencia de foto no cambia el tamaño ni el área táctil de la tarjeta. Posiciones estables, favoritos administrados y búsqueda global por nombre/código con ruta de categoría. No reordenar productos automáticamente durante la jornada. Elegibilidad de ingredientes definida en §7.

**Comandas también tiene entrada en el menú principal**, visible según permisos y contexto de negocio, además del acceso desde el POS. Ambos accesos abren la misma vista y reutilizan el mismo propietario de carga/suscripción por estación. Una tablet de cocina puede abrirla directamente sin cargar el borrador de venta ni abrir sesión de caja. Las tarjetas mantienen controles táctiles, jerarquía visual, temas y movimiento reducido definidos en este diseño.

En tablet vertical/teléfono: Mesas → Productos → Cuenta, con resumen y acción al alcance del pulgar. Apilar sin encoger controles. Plano con zoom/desplazamiento y lista equivalente. Objetivos: botones primarios 56 px, secundarios 48 px, separación 8 px, texto operativo 16–18 px, contraste/foco y etiquetas además del color.

**Apariencia de Auraly, con modo luz y modo oscuro completos.** Reutilizar ThemeToggle/next-themes y los tokens semánticos de la aplicación; no tema exclusivo del restaurante ni configuración por mesa/negocio. En luz predominan blanco en cabecera, plano, cuenta, tarjetas y diálogos, con fondo gris muy suave, bordes discretos y acento verde azulado en acciones/selección. Evitar cabecera permanentemente oscura, grandes rellenos saturados y cuadrícula decorativa dominante en el plano de venta. En oscuro usar superficies diferenciadas y texto legible, sin invertir fotografías. Estados de mesa mantienen texto/iconos además de color. Cambiar tema conserva mesa, actor, cantidades, categoría y contexto; no exige recarga. Aplicar a POS, editor, comandas y diálogos. El menú público respeta la preferencia del visitante, sin publicar la preferencia privada del cajero.

La cabecera de la cuenta reúne mesa y salón en una fila, presenta al responsable
una sola vez cuando también está atendiendo y ofrece el cambio de mesero mediante
un botón de icono identificado. Cliente y canal son botones compactos contiguos
con el valor seleccionado y nombre accesible completo. La vuelta al plano se
etiqueta **Volver**. En escritorio, toda la columna de cuenta recibe el
desplazamiento, incluso sobre el resumen. El encabezado y las líneas se pueden
recorrer desde la propia cuenta y el resumen de cobro queda al alcance al pie.
En pantalla estrecha, la pestaña Cuenta usa el desplazamiento de la página.

El encabezado ofrece un icono **Pedidos** con el mismo panel lateral de Tiendas,
sin ventas pausadas ni lecturas mientras esté cerrado. Su lista reutiliza
`OrdersWorkspace` y la consulta paginada canónica. Consultar exige `orders.read`;
recuperar para facturar exige además `orders.recover` y `sales.create`.
El panel recibe la sede y su zona horaria desde la opción del bootstrap POS
ya cargada. No depende de que se haya abierto el selector administrativo de
sedes, ni vuelve a consultar ese recurso para calcular los rangos de fecha.
La recuperación abre `/pos?workspace=orders&recoverOrder=…`, reutiliza el borrador,
claim, edición, pagos y emisor existentes de Pedidos y conserva esa vista al
refrescar. El acceso normal al POS restaurante sigue abriendo Mesas. Este contexto
solo habilita captura/cobro mientras hay un pedido recuperado: tras facturarlo o
liberarlo, permite recuperar otro o volver a Restaurante. No presenta Pausar venta.
La factura lleva `SalesDocuments.TableId` nulo y conserva su origen por
`SalesDrafts.SourceOrderId` y `OrderInvoiceLinks`, sin agregar campos o escritores.
Esta facturación de pedidos existentes no amplía el flujo de preparación para
llevar descrito más adelante.

La búsqueda de clientes reutiliza `PosCustomerSearchDialog` de Venta directa y
Tiendas. Restaurante obtiene opciones paginadas de `Parties.role-options` por rol
Cliente; no requiere abrir una sesión financiera ni crear un borrador normal.
Al elegir, el comando existente de Sales resuelve la sede principal y el canal
autoritativo. La creación rápida de clientes continúa en los POS que ya la
ofrecían; reutilizar su presentación no concede ese permiso al mesero.

El selector de canales consulta únicamente mientras está abierto y autorizado:
20 opciones visibles con una fila adicional para detectar la página siguiente,
búsqueda por nombre o código y orden estable por nombre e ID. El endpoint
existente conserva su respuesta de lista, acepta `search`, `skip` y `take`,
limita `take` a 100 y usa 50 por defecto para clientes anteriores. Los filtros y
el límite se aplican en SQL sobre canales activos del tenant, en un comando por
página, sin cargar el catálogo completo ni contar por opción. El objetivo de la
primera página, siguientes y búsqueda es p95 inferior a un segundo con 1.000
canales, medido sin builds o pruebas concurrentes.

### Interacción

- Producto simple agrega una unidad; sin mesa/cuenta activa solicita selección, sin agregar a una cuenta implícita.
- Tocar otra vez el mosaico del catálogo suma una unidad; los botones + y − de la cuenta aparecen al agregar. + conserva autor/hora del incremento; − reduce pendientes. Afectar enviados abre Cancelar/corregir (§9). **Tocar nombre, importe, cantidad como texto o cuerpo de la línea no hace nada en V1:** no abre editor, descuento ni diálogo. Modificaciones sensibles permanecen en acciones explícitas autorizadas, no en el toque de la fila.
- Modificadores por grupos administrados, mínimo/máximo, obligatoriedad y orden; extras cobrables usan precio/producto canónicos. Preparaciones distintas conservan líneas distintas.
- Agrupar visualmente no fusiona incorporaciones de diferentes autores, horas, recetas o preparaciones.
- Tocar un producto **solo lo incorpora en la cuenta online**; no dispara comanda, impresión, preparación ni inventario. Si tiene estación configurada, queda Pendiente hasta enviarse; si no la tiene, queda Directo y se cobra sin comanda. Ambos estados están confirmados por el servidor. Al sumar a una línea enviada, únicamente el incremento queda Pendiente. − reduce Pendiente o Directo; lo Enviado requiere la corrección de §9.
- Acción principal fija, táctil y visible **Enviar pendientes (N)**, donde N es la cantidad de unidades aún sin enviar de toda la mesa. Un único toque confirma el lote de todas las estaciones y devuelve a Mesas en puesto compartido. La opción secundaria **Enviar y seguir** confirma exactamente el mismo lote y conserva la vista de la mesa para capturar otra tanda; en compartido conserva la identidad verificada solo mientras siga vigente la intervención. Ambas se deshabilitan con N=0, sin conexión o durante un envío incierto. **Guardar y volver a Mesas** conserva pendientes sin enviarlos y muestra la cantidad pendiente en la tarjeta de la mesa; salir nunca envía implícitamente.
- La acción explícita **Enviar este producto** aparece junto a una línea con cantidad Pendiente y envía solo esa preparación pendiente; permanece en la cuenta para continuar capturando. No se activa al tocar el cuerpo de la línea ni permite enviar una unidad arbitraria de una línea agrupada en V1. Si se necesita separar cantidades o preparaciones, se capturan líneas distintas antes del envío. Repetir ronda crea nuevas identidades y revalida disponibilidad/configuración/precio.
- Notas y alergias se muestran en preparación. No interpretar texto libre como descuento de ingredientes o garantía alimentaria. Cambios de receta/ruta se declaran en opciones tipadas.
- Pausar conserva la cuenta online y vuelve al mapa; no factura, reserva ni envía cocina.
- Toda captura diferencia Guardando, Confirmado, Fallido e Incierto. Sin acciones esenciales por hover/doble clic/pulsación larga.
- Diálogos reutilizan lector, teclado, foco y convenciones POS; Mesas siempre permite volver.

Estados de UI: carga, vacío con acción pertinente, sin resultados, agotado, configuración inválida, conflicto, permiso insuficiente, emisión pendiente y desconexión. Sin mesas creadas, Mesas muestra **Aún no hay mesas** y Crear mesa solo a quien tiene permiso; al mesero le indica solicitar configuración. No se generan mesas ficticias ni se presenta un plano vacío como si no existieran las mesas del maestro. La falta de conexión no parece una cuenta vacía.

### Paridad con Auraly

| Operación | Acceso y comportamiento |
| --- | --- |
| Cliente, precios, descuentos, factura | Comandos/diálogos de Sales con permisos actuales. |
| Pausas normales/pedidos comerciales | Cuentas → flujos existentes. Los pedidos conservan sus reservas; no son comandas. |
| Facturas, reimpresión y devoluciones | Operaciones → documentos originales. |
| Dinero, arqueo y cierre | Operaciones → WorkSession del cajero. |
| Entrada de mercancía | Operaciones → Purchasing. |
| Salida, avería, conteo y traslado | Operaciones → Inventory. |
| Periféricos | Configuración canónica de dispositivos/impresión. |

La cuenta de mesa muestra cliente y canal de precio junto al responsable. El cliente se busca mediante la proyección paginada canónica de terceros. Un cliente con canal vigente lo impone y deshabilita la elección manual; al retirarlo desaparece ese canal. Sin canal asignado al cliente, el permiso `restaurant.price_channels.select` permite elegir o quitar un canal activo de la organización. El servidor recalcula en una sola transacción todas las incorporaciones vigentes de la cuenta con `CommercePriceResolver`, incluidos los niveles por cantidad y las promociones; el catálogo visible se actualiza con el mismo canal. Con cobros capturados se exige revertirlos antes de modificar cliente o canal, para conservar los importes pagados. La selección de cliente y su sede se incorpora al origen de la factura única al finalizar.

Abrir un flujo existente identifica claramente su contexto y conserva el de restaurante. No copiar una cuenta de mesa a otro carrito ni convertirla a pedido comercial para enviarla. Mesero tiene permisos de atención y Cajero conserva los de facturación/caja; compartir pantalla no permite al mesero heredar los permisos financieros del usuario conectado. La venta normal directa continúa en su pantalla actual; el restaurante atiende también puestos numerados de barra con el mismo ciclo de mesa.

### Consumo en mesa y para llevar: ampliación posterior al flujo por mesas

El mismo `ProductId` y el mismo inventario sirven a ambos modos; nunca se duplica una gaseosa para manejar precios distintos. **El precio actual del producto es el precio en mesa y conserva su etiqueta, formulario y comportamiento.** Los precios distintos se configuran en Canales de precios por producto y cantidad, con margen y actualización opcional al publicar nuevos costos; no hay una segunda lista persistida de «precios para llevar» en Restaurante y bar. Un pedido para llevar podrá elegir el canal que corresponda, sujeto al canal obligatorio del cliente cuando exista. Sales resuelve el precio en servidor al incorporar, conserva precio y origen en la línea y la factura respeta ese snapshot. Los impuestos se calculan con el motor fiscal vigente, sin deducirlos del nombre del producto ni aplicar un recargo oculto. La carta QR de mesas muestra el precio actual; una eventual carta para llevar debe indicar su propio precio cuando aplique un canal.

**Para llevar no ocupa una mesa ficticia.** Una acción propia en el POS restaurante abre una orden online numerada por sede, con `TableId` nulo y el modo `Takeaway`. Comparte catálogo, captura, comanda opcional, cobros, WorkSession y emisión única de factura con restaurante; la sesión pertenece al cajero conectado. Un producto que requiere preparación conserva su ruta y comanda; un producto sin estación pasa directamente al cobro. La factura se crea una sola vez al completar los pagos y conserva mesa nula. El precio actual se aplica a las cuentas abiertas desde el plano, y el canal elegido para llevar solo a órdenes de ese modo. La venta directa actual y sus tenants conservan sus precios y contratos. Esta ampliación necesita su propio borrador/ticket online y pruebas de regresión antes de habilitarse; no se improvisa con la tabla de mesas ni se simula desde la pantalla de venta directa.

Las pestañas de categorías del POS representan las **áreas activas del tenant con productos activos vendibles**, incluidos los clasificados en sus líneas, grupos o subgrupos. No hay una lista fija de nombres ni filtro por existencias o por sede para decidir qué áreas aparecen. `catalog.ActiveProductAreas` es la consulta compartida por restaurante y tiendas; los precios y la validación de venta conservan su contexto de sede. Al elegir un área, el buscador canónico incluye sus descendientes antes de paginar. `IsBrowsable` sigue gobernando el menú público; no oculta estas áreas internas del POS.

## 4. Estudio de salón: editor personalizable

### Inicio y composición

Ruta: Configuración → Restaurante → Salones y mesas. Nombre: **Estudio de salón**. Iniciar con Plano vacío, Plantilla editable o Mi plano como fondo. El asistente solicita salón y dimensiones; para imagen permite calibrar una distancia conocida o trabajar en proporción, identificado como tal. No inferir medidas del local desde la referencia visual del usuario.

**Maestro de mesas, independiente del dibujo:** en esa misma ruta, la pestaña Mesas permite crear una mesa individual o un lote con numeración y vista previa, editar sus datos y desactivarla cuando esté libre. Una mesa tiene identidad estable (`TableId`), `BusinessId`, número/código único dentro del negocio, nombre opcional, capacidad opcional, salón opcional, vigencia y versión. Su estado de atención proviene del ciclo de §6, no de un campo libre del formulario. La creación exige solo número/código y negocio; ni plano, coordenadas, forma, fotografía ni publicación son requisitos para atenderla. No se crean mesas automáticamente al seleccionar Restaurante y bar: **las mesas creadas por el negocio aparecen automáticamente** en la vista de Mesas. Cambiar número/salón o desactivar una mesa ocupada se bloquea hasta liberarla, conforme a la versión visual publicada. Una mesa desactivada conserva factura, auditoría e identidad histórica; no se reutiliza su ID ni se la elimina con una publicación del plano.

Crear mesa desde el maestro, desde la acción autorizada de Mesas o desde Estudio de salón usa el **mismo comando de Sales y la misma identidad**; Estudio solo añade o cambia su representación. Al arrastrar una mesa nueva, se confirman primero sus datos en el formulario breve y queda visible en la Lista aun si el plano sigue en borrador. Deshacer una colocación en el editor no deshace un alta ya confirmada del maestro. Moverla, cambiarle forma o quitarla del dibujo no crea, desactiva ni borra la mesa comercial. Cuando no hay plano publicado, la Lista/tarjetas del maestro es la superficie operativa por defecto; el borrador visual no mueve mesas en servicio hasta Publicar.

Escritorio: biblioteca lateral, lienzo dominante e inspector de selección. Tablet: biblioteca/inspector plegables. Herramientas: seleccionar, mover lienzo, zoom/encajar, guías, deshacer/rehacer, vista previa y Publicar. Arrastrar desde biblioteca o tocar objeto y tocar lienzo son alternativas equivalentes.

### Herramientas V1

| Elemento | Personalización |
| --- | --- |
| Mesas | Circular, ovalada, cuadrada, rectangular, esquinas redondeadas y polígono simple editable; número/nombre, capacidad, tamaño, orientación, color base y sillas. |
| Barra | Recta, en L o contorno poligonal; puestos independientes numerados cuando reciben cuentas. Dibujar Barra no crea una estación automáticamente. |
| Construcción | Paredes por segmentos con espesor, puertas/apertura visual, ventanas, columnas y divisiones; guías para unir extremos. |
| Referencias | Cocina, baños, entrada, escalera, plantas, etiquetas, zonas y objetos genéricos con forma/nombre. Sin efectos comerciales por dibujarlos. |
| Manipulación | Arrastrar/soltar, tiradores para tamaño/giro, campos numéricos, mover por teclado, duplicar, selección múltiple, alinear/distribuir, agrupar y bloquear. |
| Creación rápida | Lotes de mesas por filas/columnas con numeración y preview; duplicar salón exige códigos nuevos. |
| Capas | Fondo, estructura, mobiliario y mesas; mostrar/ocultar/bloquear. |
| Apariencia | Colores/materiales planos, etiquetas y sillas opcionales. Estados operativos mantienen texto/contraste sobre el estilo elegido. |

Geometría personalizada como datos vectoriales validados, nunca scripts/HTML del usuario. Fondos mediante almacenamiento de archivos existente con scope, validación de formato/tamaño y versión. Plantillas y biblioteca administrables se obtienen de catálogos; fixtures de la maqueta no se trasladan como listas quemadas a producción.

### Representaciones y publicación

Tres representaciones: **Plano detallado**, **Plano simplificado**, **Lista de mesas**. Los planos comparten coordenadas; simplificar oculta decoración, no reacomoda. Lista/tarjetas con número, salón, capacidad y estado, búsqueda y filtros; es plenamente operativa sin plano publicado y muestra también **Sin ubicar** cuando un plano no representa alguna mesa activa. Las tres consumen el mismo estado autorizado de mesas/cuentas, sin otra fuente ni consultas duplicadas. No se incluye 3D.

Autoguardado online del borrador de plano con estado visible y recuperación. Deshacer/rehacer dentro de sesión. Una concesión de edición por salón, validada en servidor y con versión: otro editor ve lectura o toma control autorizado explícitamente. Desconexión suspende cambios y exige reconciliar, sin publicar una copia local obsoleta.

Publicación con preview y validación: códigos únicos por negocio en el maestro, dimensiones positivas, límites del salón, polígonos simples, referencias válidas; mesas superpuestas o atravesadas por paredes bloquean. Superposición decorativa puede advertirse y confirmarse. Publicar no exige ubicar todas las mesas: las restantes siguen atendibles en Sin ubicar. El dibujo no certifica aforo o normas de construcción.

Mesa ocupada mantiene identidad, número, salón y geometría publicados hasta liberarse. Se admiten cambios en mesas libres/decoración que no invadan ocupadas. Desactivar/eliminar lógicamente conserva historia. Revertir plano pasa las mismas validaciones y nunca restaura estado financiero. La publicación emite una versión completa por push; todas las pantallas muestran el mismo plano.

## 5. Meseros, autorización y equipos

### Rol y cuenta de usuario

Agregar Mesero al formulario de Terceros, filtros y role-options paginado canónico. Relación especializada TenantId + PartyId, única y compartida por todas las sedes, con estado, código/nombre corto opcionales, versión y auditoría. No existe habilitación de Mesero por negocio ni el control Puede atender en esta sede. Misma persona, sin duplicar identificación/contactos, sin IsWaiter en Parties y sin reinterpretar Seller. Recorrido de alta visible en configuración: crear/elegir Tercero → marcar Mesero → vincular manualmente Usuario → asignar permiso de atención y, si se desea acceso rápido con clave en puesto compartido, configurar secundaria de atención. La contraseña principal también es válida para este propósito. El usuario conserva las reglas existentes de acceso a contextos y permisos; el rol comercial no concede ni limita por sí mismo acceso a una sede. El formulario distingue **Sin usuario**, **Usuario inactivo**, **Falta permiso de atención** y **Listo para atender con su usuario**; no confunde alta del rol con acceso efectivo.

**Marcar Mesero no crea/vincula Usuario ni permite login.** Guardar su configuración sin usuario es válido; se muestra Sin usuario vinculado. Un administrador lo vincula manualmente después por el flujo existente AppUsers.PartyId y asigna permisos. Empleado, Mesero y Usuario son independientes; no activa nómina ni WorkSession. La credencial secundaria pertenece a Authorization.

**Rol de acceso Mesero:** existe como rol independiente en Roles/Permisos y se asigna manualmente al usuario. Incluye atención de mesas, lectura de los productos/precios necesarios, captura y ajuste de cantidades pendientes, notas/modificadores, envío de comandas, precuenta y registro de entrega/finalización de la atención. Las correcciones de enviados y cancelaciones siguen las autorizaciones de §9. **No incluye `sales.create`, cobros, medios de pago, apertura del cajón, movimientos/cierre de caja, devoluciones financieras ni aprobación supervisora.** Tampoco necesita permisos administrativos para crear terceros, productos o mesas. Se aprovisiona desde el catálogo canónico de Authorization, sin copiar el rol Cajero ni crear otro sistema de roles. Las migraciones preservan permisos actuales y personalizaciones del tenant. Marcar Mesero en Terceros no asigna este rol de acceso automáticamente.

Un usuario puede tener **Mesero**, **Cajero** o **ambos roles**, asignados explícitamente mediante la administración actual. Mesero solo toma pedidos; Cajero conserva su operación financiera; con ambos, el usuario puede atender y facturar con sus permisos efectivos, sin duplicar la cuenta de usuario ni la sesión. No hay herencia automática entre roles. En una intervención secundaria de atención solo toma pedidos, aunque ese usuario tenga además Cajero: para ejercer sus permisos financieros debe ser el usuario conectado por el flujo actual. El modo de POS lo determina la sede y el login determina al usuario de la sesión de trabajo; atender una mesa no lo sustituye.

Desactivar Mesero afecta al rol del tenant y exige resolver sus mesas a cargo mediante relevo o cierre en todas sus sedes. Revoca nuevas intervenciones y conserva historial y las identidades de sus otros roles; no hay desactivación comercial de Mesero por negocio. La [decisión del maestro de personas](../decision-maestro-parties-roles-sedes-y-cuentas-usuario.md), leída con la migración posterior de maestros por tenant, sigue siendo autoridad de identidad.

### Acceso a mesa

En **Crear/Editar sede → Restaurante y bar → Atención** se expone una sola configuración persistida por `BusinessId`: **Pedir clave al seleccionar mesero** (predeterminado activado) y **Restringir pedidos al mesero responsable de la mesa** (predeterminado desactivado). Configuración → Restaurante enlaza a ese formulario; no mantiene otra copia. Los controles solo se muestran cuando la sede tiene modo Restaurante y bar; al crearla se pueden definir en el mismo formulario. La API valida ambos valores y rechaza la combinación *restringir responsable = sí / pedir clave = no*, porque permitiría seleccionar el nombre del responsable para eludir la exclusividad. Personal/Compartido describe el contexto de acceso verificado por el servidor **para cada dispositivo/sesión**, no una opción excluyente del negocio: una misma sede puede operar simultáneamente con computador compartido y tablets personales. El cliente no puede cambiar este contexto para eludir la política.

La pantalla de sede guarda y devuelve la política en el mismo contrato de negocio; no agrega una consulta por mesa, producto o render. El servidor vuelve a comprobar la versión/política al iniciar la intervención y en las mutaciones sensibles para que un cambio administrativo surta efecto sin refrescar la tablet. Esta configuración no modifica las ventas directas, sus borradores ni la caja local.

| Contexto | Restricción desactivada | Restricción activada |
| --- | --- | --- |
| Tablet personal | Al entrar a una mesa se aplica la exigencia de clave de la sede; mientras permanece en ella conserva su intervención. | Se valida además que sea el responsable; otro mesero requiere aprobación supervisora antes de recibir el borrador. |
| Puesto compartido | Seleccionar mesero autorizado. Si la sede pide clave, validar su contraseña principal o secundaria antes de abrir; si no la pide, la selección basta y la auditoría registra también el usuario conectado. Cualquier mesero autorizado puede intervenir. | La sede exige clave: seleccionar y validar al mesero con contraseña principal o secundaria; si es otro responsable, además aprobación del supervisor. |
| Usuario con `restaurant.tables.open_without_waiter` | Si la sede pide clave, también Administrador y Cajero seleccionan mesero y validan su clave. Solo cuando no pide clave pueden abrir directamente con su usuario. Cambiar mesero conserva la política y la autoría. | Siempre seleccionar y validar mesero. El permiso permite el relevo auditado del responsable, con comparación de versión; no evita la identificación. Cobrar sigue exigiendo `sales.create`. |

Mesa libre se asigna al usuario que la abre: mesero identificado o usuario conectado con permiso de apertura directa. Sin restricción, ese responsable es referencia histórica, no exclusividad. **Identificación y exclusividad son reglas distintas:** la sede decide si el puesto compartido pide clave, y la exclusividad por responsable solo puede activarse cuando sí la pide para la selección de mesero; el permiso explícito de apertura directa autoriza el acceso del propio usuario solo si la sede no exige clave, y conserva el relevo auditado. La identidad seleccionada sin clave se registra como **mesero declarado por el usuario conectado**, no como verificación personal; ambos quedan en auditoría. En tablet personal se conserva la sesión de usuario, pero entrar en otra mesa aplica la política de identificación de la sede y la restricción de responsable. No atribuir al responsable histórico lo que agregó otra persona. Registrar por separado usuario del puesto, mesero verificado o declarado y supervisor; la credencial no constituye prueba biométrica.

**Flujo táctil del computador compartido:** para Mesero sin apertura directa, tocar Mesa → hoja de **¿Quién atiende?** con meseros activos y búsqueda → tocar nombre → si la sede lo pide, campo táctil enmascarado **Tu clave** → validar contraseña principal o secundaria → abrir/crear cuenta y mostrar catálogo/cuenta. Con `restaurant.tables.open_without_waiter` y la exigencia de clave desactivada, tocar Mesa abre directamente la cuenta; el encabezado fijo muestra Mesa, salón, responsable y usuario que atiende. **Cambiar mesero** abre la misma hoja para asignar uno; exige su clave cuando la sede la configura y actualiza responsable y versión con auditoría si difiere. El regreso a Mesas está en la cabecera general, sin ocupar una fila entre cuenta y productos. La contraseña secundaria de atención puede configurarse como cuatro dígitos numéricos para uso rápido; la principal conserva sus reglas de login. Si la sede no pide clave, seleccionar al mesero basta desde un puesto autenticado; la auditoría conserva usuario conectado y mesero declarado. Usuario de mesero inactivo/sin vínculo/permiso nunca aparece como elegible. No se guarda la clave en navegador, borrador ni auditoría; se limitan intentos. Las incorporaciones directas se atribuyen al usuario conectado, no a un mesero ficticio. La secundaria de atención tiene propósito separado de la credencial actual de aprobación supervisora.

La verificación concede una intervención ligada a tenant, sede, mesa, mesero y sesión autenticada del puesto. Sales comprueba esa intervención, permisos y política antes de **cada** lectura privada y mutación; no acepta un `WaiterUserId` enviado por el cliente como prueba de identidad. El permiso `restaurant.tables.open_without_waiter` permite al usuario conectado acceder directamente sin intervención y usar su propia identidad únicamente si la sede no exige clave de mesero. Si la exige, también el Administrador presenta una intervención validada. El bootstrap existente entrega esta política para evitar la apertura directa en pantalla; la autorización canónica de atención la revalida mediante una consulta acotada por tenant/sede en cada solicitud de mesa sin intervención. Las solicitudes con intervención mantienen su validación vigente, sin consultas por producto ni polling. Si ese usuario selecciona Cambiar mesero, la intervención autenticada y el cambio de responsable de una cuenta abierta se guardan en una transacción con comparación del responsable vigente; si la cuenta cambió, no queda una intervención válida. Los ítems históricos conservan su autor; los siguientes usan el mesero seleccionado. No hay temporizador propio de restaurante que interrumpa una toma de pedido. Al salir a Mesas, enviar y volver, cambiar de mesa o finalizar la sesión conectada termina la intervención. **Enviar y seguir** conserva la misma intervención mientras permanece en esa mesa y la sesión conectada sigue válida. Otra mesa o un nuevo mesero exige nueva identificación, excepto el acceso directo autorizado. La pantalla compartida vuelve al mapa sin dejar visible una cuenta anterior; el cajero conserva su acceso financiero independiente.

Supervisor aprueba ejecutor, cuenta y acción mediante mecanismo canónico consumible; ejecutor y aprobador son distintos. Aprobar no concede descuentos/cobro. El relevo desde **Cambiar mesero** requiere el permiso de apertura directa del usuario conectado y es una acción auditada con control de concurrencia; no altera ítems ya agregados. En puesto compartido, **Enviar y volver**, Guardar y volver o Mesas cierran la intervención; **Enviar y seguir** la conserva mientras permanece en esa mesa. Tablet conserva su sesión personal. No se cierra WorkSession del cajero.

Activar restricción con cuentas abiertas exige resolver responsables faltantes, sin asignarlos al administrador por defecto. API protege lectura del borrador y cada mutación. Mapa expone solo resumen autorizado. Política, permisos y credenciales revocados se revalidan online.

### Caja y pantallas

**La sesión de trabajo pertenece al usuario que inició sesión con usuario y contraseña, exactamente como hoy.** Restaurante reutiliza login, apertura/retoma, titularidad, cobro y cierre de WorkSessions sin modificar sus reglas. Ese usuario puede ser Cajero, Mesero o ambos; el rol no cambia quién es el usuario conectado. En un puesto compartido, otros meseros se seleccionan y, cuando la sede lo exige, se verifican con su clave principal o secundaria para abrir mesas y tomar pedidos: esa intervención no es un nuevo login, no abre otra jornada, no cambia el usuario conectado ni su sesión de trabajo y no habilita facturación delegada. La cabecera distingue **Usuario conectado** y **Mesero del pedido**, además del responsable de la mesa cuando corresponda.

Tablet personal: el mesero identificado por su login toma pedidos aplicando la política de clave al entrar a la mesa, según §5; no necesita abrir una jornada financiera ni recibe permiso de facturación por ese login. El cajero recupera la misma cuenta online y la factura desde su contexto habitual. La cuenta de mesa pertenece al negocio; no queda bloqueada por cerrar la jornada en la que se inició. Cierre informa mesas abiertas sin facturarlas/cancelarlas automáticamente; otro cajero autorizado podrá cobrarlas con su contexto habitual. El cambio de usuario y de sesión de trabajo sigue exclusivamente el funcionamiento existente.

Una pantalla permite atención y el acceso habitual a facturación del usuario conectado. Dos pantallas del mismo computador mantienen las superficies online de Atención y Caja: Atención usa capacidad limitada al pedido, sin recibir el token financiero pleno ni convertir la clave secundaria en una sesión de sistema. Finalizar una intervención de mesero termina solo esa intervención; no cierra ni sustituye el login o WorkSession actuales. Tablets de meseros y cocina son independientes del número de monitores.

Permisos nuevos se registran en Authorization: administrar restaurante/plano/comandas, atender, ver/iniciar/listo/entregar, trasladar/relevar, aprobar intervención y cancelación preparada. Reutilizar permisos existentes de descuentos, factura, devolución, impresión e inventario. Administrador los recibe por sincronización determinista. Aprobar una pérdida vinculada no concede al mesero permiso general de averías.

## 6. Borrador independiente, factura y auditoría

### Ciclo

Cuenta: Abierta → En emisión → Facturada, o Abierta → Cancelada. Pausa/Precuenta son indicadores de Abierta. Cancelación pendiente impide emitir lo afectado hasta resolverla. Al iniciar emisión se congela versión/total y no se aceptan nuevas capturas.

Mesa: Libre, Ocupada, Por limpiar, Fuera de servicio. Entrar a la mesa crea o recupera el borrador para consultar el catálogo, pero la mesa se muestra Libre mientras la cuenta abierta no tenga productos vigentes. Al incorporar uno se muestra Ocupada; si se retiran todos antes de facturar, vuelve a Libre y conserva el borrador para reutilizarlo. Facturada queda Ocupada/Pagada hasta resolver entregas y salida de clientes; una vez resueltas las entregas, la tarjeta ofrece la acción autorizada **Cliente salió** para finalizar atención, que conduce a Por limpiar o Libre si limpieza está desactivada. En Por limpiar, **Mesa lista** la deja Libre. Solo entonces puede abrirse otra cuenta en esa mesa; facturar no la libera ni crea automáticamente el siguiente borrador. Fuera de servicio solo sin ciclo ocupado. No nuevas cuentas simultáneas ni cambios de estado arbitrarios.

Abrir explícitamente fija OpenedAt del servidor aunque todavía no haya productos; la ocupación visible depende de las incorporaciones vigentes. El borrador existente se recupera al volver a entrar y agregar o quitar productos no repite la apertura. Restricción transaccional única de origen activo por mesa. Traslado solo a mesa libre del mismo negocio/bodega: conserva origen, responsable, rondas y autoría; notifica nueva ubicación. Origen/destino se bloquean en orden estable. No fusionar cuentas.

### Datos y enlace de emisión

Sales incorpora persistencia de salones/planos/versiones/objetos, mesas, estaciones/comandas, **borradores gastronómicos**, incorporaciones, rondas/revisiones, preparación y vínculos de efectos. Catalog incorpora receta/componentes/versiones/modificadores; Parties incorpora Mesero. No se crean job tables nuevas ni tabla de visita adicional.

Cada borrador recibe origen permanente. Incorporación tiene producto, cantidad, autor, evidencia de identidad, hora/orden, receta/modificadores y versión. El resumen puede agrupar, pero no destruir proveniencia. Reducir cantidad conserva quién incorporó y quién corrigió. Una única línea agregada con un solo mesero no puede representar contribuciones de varias personas: al emitir se separan los detalles necesarios.

**El endpoint normal conserva su función:** valida y persiste los metadatos nullable de §1 y ejecuta su emisor actual. SoldByUserId/WorkSession corresponden al usuario conectado, como hoy. ReceivePosSaleService exige que SoldByUserId coincida con la identidad online autenticada: esa validación se mantiene. El mesero que agregó productos queda en AddedByUserId y en la auditoría de pedidos; no sustituye al usuario que factura ni exige una identidad financiera delegada. IDs de mesero/mesa se validan en tenant/negocio cuando están presentes; jamás confieren permisos.

AddedByUserId referencia AppUsers.UserId; no usar un campo ambiguo que admita indistintamente UserId o PartyId. AppUsers ya vincula PartyId. Para esta V1 toda intervención tiene mesero seleccionado y usuario vinculado; cuando la sede exige clave, además se verifica personalmente. No se necesita otro PartyId público en el detalle. La auditoría congela también la persona/rol, nombres históricos, usuario conectado y método de identificación o declaración al capturar; no reconstruye autoría histórica desde un vínculo de usuario editable. Desactivar usuario o cambiar su vínculo no borra ni reasigna la autoría anterior. En restaurante, el servidor obtiene autor/hora del borrador autorizado y rechaza discrepancias en la emisión; no confía en un ID de mesero suministrado libremente por el cliente. En compartido, AddedByUserId es el mesero seleccionado y validado conforme a la política de sede, no el cajero de la sesión financiera ni el supervisor que aprobó. Si dos usuarios agregan el mismo producto se conservan incorporaciones/detalles distintos.

La coordinación del borrador nuevo vive en Sales, fuera de OnlineSalesDraftService/OnlineSalesCheckoutReceipts. Al confirmar la cuenta gastronómica registra en su propio estado un intento durable: origen, versión, usuario conectado/WorkSession, DocumentId e idempotencia compatibles con la emisión existente y hash del snapshot. Usa el mismo endpoint/servicio de emisión, sin otro cálculo o factura intermediaria. El vínculo servidor DocumentId → origen permite resolver auditoría/receta sin nuevos campos públicos. El reintento conserva la identidad del intento original y no repite el cobro. Debe quedar preparado antes de enviar a emitir y ser único por origen/documento. Un estado de intento/recibo no es otro borrador ni una cola de facturación.

La implementación valida la procedencia contra ese intento, no infiere una receta histórica solamente porque TableId sea no nulo. La factura conserva mesa y autor/hora nullable; etiquetas históricas de mesa/mesero se congelan internamente para que renombrar no cambie impresos. Atribuciones y contexto se guardan junto al snapshot aceptado. Fallos entre emisión y limpieza se reconcilian mediante DocumentId/clave originales, nunca reenviando como otra venta.

Tras documento aceptado, recibo/vínculo durables y referencias de auditoría/comandas seguras, puede purgarse el contenido del borrador. La mesa conserva referencia al ciclo/documento ocupado, sin copiar líneas. No cascadas desde borrador a eventos, comandas, pérdidas o recibos. Un cancelado sin factura conserva historia y soportes; no requiere factura cero. La limpieza se recupera por el ciclo propietario, sin crear worker de purga exclusivo.

### Precuenta y cobro

Mesero imprime precuenta con referencia/QR, mesa, revisión, fecha/hora, líneas y total: **Precuenta**. QR solo localiza cuenta para operador autorizado. No registra pago ni consume numeración fiscal. Lleva el dinero a caja, donde el cajero confirma el pago y factura. El mesero acumula ítems en el pedido/borrador de la mesa; la factura nace cuando la emite el cajero. **La precuenta imprime el estado vigente de la cuenta abierta**, incluidas las cantidades pendientes de envío. La revisión recibida del cliente no bloquea esta lectura: el snapshot y su auditoría conservan la versión actual bajo la transacción canónica. Una cancelación aún no aplicada conserva la cantidad registrada; los productos cancelados se excluyen. Las restricciones de pendientes y cancelaciones se mantienen para facturar. Imprimir la precuenta no abre caja automáticamente. La acción abre directamente el diálogo del navegador mediante el mismo iframe y renderer de impresión del POS; no abre una ventana adicional con otro botón para imprimir. El documento usa el diseño compacto de comprobante, con columnas de producto, cantidad y valor, separadores y totales alineados; muestra la mesa y un único título **Precuenta**, sin marca fija. La cabecera de la cuenta identifica «Mesero» y su nombre sin negrita, con la acción textual «Cambiar mesero». «Cambiar mesero» usa botón con borde y fondo; «Pedidos» aparece en el encabezado del panel de ítems y abre el panel deslizante existente.

Usuario conectado con permiso de facturación toca mesa → Facturar → cobro táctil propio de restaurante. Inicialmente está seleccionado el saldo completo; también puede elegir cantidades de productos aún no cubiertas para recibir solo esa parte. Cada cobro parcial se registra de forma durable y auditable en la cuenta gastronómica, con productos/cantidades, medios, importe, cajero, sesión e idempotencia. No se llama al emisor de facturas ni se libera la mesa al guardar un cobro parcial. Al reabrir Facturar se ven primero las cantidades pendientes y debajo las ya pagadas (incluso del mismo producto parcialmente cubierto), los cobros recibidos y el saldo; el total para cobrar considera solo cantidades pendientes y no se cobra dos veces una misma cantidad. Cada cobro aplica al medio de pago el ajuste al centenar del consumo seleccionado mediante la misma política de Venta Directa ($7.546 → $7.500; $7.550 → $7.600); conserva el importe exacto de los productos y `RoundingAdjustment` por separado, mientras la propina se registra fuera de la venta. La factura conserva la suma de ajustes efectivamente registrados, que puede diferir de redondear una vez el total de la mesa. Los cobros históricos se conservan sin recalcularlos. El esquema permite que el pago consolidado y su reporte con mesa contengan un ajuste acumulado fuera de ±$50; cada cobro nuevo conserva el límite individual en PosPaymentRoundingPolicy y RestaurantCollectionService. SalesPayments valida que el importe cobrado sea positivo; los únicos writers siguen siendo los canónicos de ventas/servicios, y la recepción de Venta directa/Edge rechaza el ajuste agregado antes de persistir. El cambio de CHECK no reescribe pagos, cartera, asientos ni proyecciones históricas. El despliegue coordina esquema, API y frontend; los clientes anteriores deben cargar la nueva vista antes de recibir nuevos parciales con esta política. Después del primer cobro con redondeo independiente, un rollback de aplicación debe conservar un writer compatible con el agregado registrado: no se restaura la restricción de ±$50 ni se recalculan/revierten cobros automáticamente. Antes de promover se verifica la migración y se conserva el backup/PITR del procedimiento canónico. Solo el checkout de restaurante preparado en servidor puede usar ese agregado, validado contra los cobros y su versión; Venta directa, Pedidos y Edge mantienen su redondeo único y no aceptan metadatos de mesa desde entradas externas. Al completar el saldo, se envía **una sola factura** con todos los productos y la suma de medios de pago mediante el emisor online vigente. El intento de emisión es idempotente: un fallo no borra cobros ni permite repetir la captura de dinero. El recibo final vincula el único documento con la mesa y sus cobros. Una cuenta con cobros parciales solo se puede cancelar tras revertir esos cobros, con auditoría y autorización. Reducir o quitar un producto valida exclusivamente sus unidades cubiertas por cobros vigentes; se permite reducir las unidades sin pagar del mismo producto y quitar otros productos sin pago. Para modificar unidades pagadas se debe anular antes el cobro que las incluye, sin reversión automática. El borrador expone las unidades cubiertas en su misma lectura por conjunto. La respuesta de capturar/anular actualiza la versión y las cantidades cubiertas del único borrador frontend, sin otro GET. Los importes monetarios se capturan con agrupación colombiana y hasta cuatro decimales; no se ocultan diferencias menores a un peso. El estado del pago permanece junto al botón de cobro, en un panel neutro con importe grande: «Faltan», «Cambio a entregar» o «Pago completo». El pago exacto muestra solo el texto, sin $0; el cambio incluye el efectivo sobrante de la propina y no se duplica un aviso amarillo por la diferencia de consumo. Esta presentación reutiliza los importes ya calculados y no modifica los medios, la captura ni el cierre de caja. Al terminar un pago parcial o volver a «Todo lo pendiente», el importe sugerido se inicializa con el saldo actual y el ajuste aplicable, sin reutilizar la propina anterior.

Como la factura online actual atribuye los pagos a una sola WorkSession, todos los cobros parciales de una cuenta quedan ligados a la misma sesión y no puede cerrarse esa sesión mientras existan cobros recibidos pendientes de facturar o revertir. Esta restricción específica evita dinero recibido fuera del arqueo o atribuido a otra caja, sin cambiar el flujo de venta directa ni permitir que una clave de mesero cobre. Si en el futuro se permiten cobros que crucen jornadas, hará falta una cuenta de anticipos y conciliación entre sesiones; no se simula esa función con pagos locales del navegador. Cambios posteriores a precuenta muestran Consumo actualizado. Para facturar se bloquean productos por enviar, cancelaciones pendientes o resultado incierto; se permiten entregas pendientes indicadas, sin marcarlas listas por cobrar.

UI distingue emisión, confirmación financiera y estado fiscal. Una falla DIAN/contable no repite cobro/stock. El borrador no declara éxito sin recibo autoritativo. Después de facturar, correcciones usan documentos de §9.

### Auditoría completa

Cada mutación y evento de negocio se guarda transaccionalmente: apertura, agregar/quitar/cantidades, precios/descuentos, notas/modificadores, actor/autorización, envío/corrección/cancelación, preparación, traslado, precuenta/impresión/copia, intentos/resultados de cobro/emisión, cierre y configuración. Efectos externos distinguen solicitud/acuse/resultado. Si falla auditoría no se confirma la mutación.

Evento: ID, origen, tenant/business, mesa contextual, incorporación/ronda/revisión, usuario efectivo, mesero verificado y evidencia de autenticación, supervisor, dispositivo/superficie, hora servidor, secuencia/versión, operación/correlación, motivo y antes/después relevantes. No contraseñas/tokens/datos de tarjeta ni copia de estos hechos a logs inseguros.

Consulta por origen antes de factura; factura usa su vínculo interno al mismo origen. No copiar/reasociar evento por evento al emitir ni editar pasado: corrección crea nuevo hecho. Retención sobrevive al borrador y respeta política documental/privacidad canónica. Identidad histórica mínima no depende de usuario activo.

CentralAuditPolicy actual usa whitelist EF y no garantiza auditoría comercial completa. Extender AuditLogs/contratos e índices de origen/secuencia con escritura enlistada en la transacción Sales; no truncar hechos con límites de diagnóstico ni crear otra auditoría gastronómica. Consulta paginada en el servicio actual.

## 7. Productos, recetas e inventario

### Ingredientes y receta

En Productos, checkbox **Es ingrediente**: “Se utiliza en recetas y no está disponible para venta directa”. Sigue visible en compras, administración e inventario. El catálogo de venta online excluye ingredientes de mosaicos, búsqueda, favoritos y códigos; Sales valida adición directa por ID. No desactivar el producto globalmente para ocultarlo.

La clasificación de ingrediente es del producto compartido por tenant: antes de activarla, Catalog comprueba borradores, pedidos, cuentas y rutas de **todas** las sedes afectadas. No reclasificar automáticamente fichas históricas. Una sede configurada como Venta directa no recibe mesas ni comandas por compartir la ficha.

**Alcance de estación:** `Products` conserva una sola ficha y clasificación por tenant. La asignación de un `ProductId` a una estación es únicamente una ruta operativa por sede: una hamburguesa puede enviarse a cocinas diferentes en sedes distintas sin duplicar ni redefinir el producto. Los precios publicados conservan el alcance por sede que ya tenían; la ruta de comanda no cambia precios ni inventario.

**Avance de implementación:** la ficha global ya tiene `IsIngredient` con valor inicial falso, edición en Productos y respuesta de catálogo compatible con clientes antiguos. La búsqueda y adición online de venta directa y de mesas lo excluyen en servidor; los pedidos online tampoco lo ofrecen ni aceptan por ID. La ruta a estación rechaza ingredientes. El catálogo de caja local descarga el campo independiente `IsIngredient` sin alterar `IsActive`; la caja filtra ingredientes en búsqueda, lector y adición por ID. La clasificación se bloquea si el producto aparece en borradores, pedidos, cuentas o rutas. Existen edición y publicación versionada de receta, producción manual y consumo de componentes con su costo reconocido mediante el motor documental compartido, según la regla siguiente.

La clasificación se proyecta del lado servidor en los catálogos de venta compatibles. La caja local conserva su enrolamiento y descarga todos los productos con `IsIngredient` propio; ese campo no cambia `IsActive`. El delta se emite para todas las sedes del tenant. La versión local que entiende el campo filtra ingredientes al buscar, escanear y agregar. Una caja desconectada conserva el último catálogo y puede aceptar ventas con información anterior hasta reconectarse; este límite de sincronización debe quedar visible en la operación y probarse, sin prometer revocación instantánea offline. Los binarios locales anteriores que ignoran el campo necesitan actualizarse para aplicar el filtro; el formato histórico de facturas y su conciliación permanecen iguales.

Sección Receta del producto preparado: solo ingredientes activos autorizados, con cantidad positiva por unidad vendible y unidad compatible. Un mismo ingrediente en varias recetas; no familias/ProductLinks, subrecetas o ciclos. Conversión y precisión proceden del catálogo de unidades.

En la ficha de una hamburguesa, la sección Receta permite elegir Pan, Carne y demás productos con `IsIngredient=1`, con la cantidad exacta de inventario por una unidad vendible. La receta puede registrarse aun cuando la hamburguesa controle su propio stock. No hay otro selector de modalidad: el consumo se determina por `ManageStock` y por la existencia de una receta publicada válida.

La receta se captura al crear o editar la ficha y se confirma con **Guardar producto** dentro de la misma transacción de catálogo. En la consulta de la ficha se muestran sus ingredientes y cantidades. Asignar un ingrediente no exige saldo disponible: la política de negativos de la bodega se aplica cuando se confirma el consumo, al facturar o producir. El ingrediente sí conserva control de inventario para que ese consumo pueda contabilizarse.

Receta versionada/publicada; la ronda congela versión, cantidades y modificadores de cada incorporación. Una ronda posterior puede usar nueva receta, sin recalcular lo enviado. Notas libres no alteran stock; omisiones/extras que cambian receta tienen efecto tipado. Extras destinados a otra estación se agregan como producto separado en V1.

No desmarcar ingrediente en recetas activas sin resolver dependencias. Cambios que invaliden cuentas abiertas requieren resolución/revalidación explícita. Migración deja productos existentes sin marcar, sin inferencia por nombre.

### Regla única de consumo

**Ampliación funcional acordada el 2026-11-04:** la
ficha distingue dos listas de composición: **Ingredientes** y **Combo**. Son
mutuamente excluyentes: una versión activa del producto puede tener ingredientes
o productos de combo, nunca ambos. Ingredientes conserva la selección exclusiva
de productos activos marcados `IsIngredient=1`. Combo selecciona productos
terminados activos con `IsIngredient=0`; incorporarlos no cambia su clasificación
ni impide venderlos individualmente. La exclusión se valida en servidor y en la
transacción de guardado/publicación de la composición, también ante concurrencia;
no basta ocultar una sección en UI.

Catalog conserva el propietario y versionado de composición existente. Se amplía
su contrato con una modalidad única respaldada por catálogo; los indicadores de
consulta de Products se derivan de esa modalidad, no son dos interruptores
manuales ni un segundo motor de combos. Cambiar de modalidad no
elimina versiones históricas ni modifica cuentas, facturas o consumos aceptados.
La UI muestra la lista de la modalidad elegida y no conserva renglones activos
de la otra al guardar. Componentes y cantidades son explícitos, sin selección
variable durante la venta en este alcance.

**Indicadores automáticos acordados el 2026-11-04:** Products expone
`HasIngredients` (tiene lista de ingredientes vigente y no vacía) e `IsCombo`
(tiene lista de productos de combo vigente y no vacía), ambos booleanos y de
solo lectura para los clientes. `IsIngredient` conserva su significado distinto:
el producto mismo es un insumo. No se usa el nombre Producto terminado como
indicador de receta, porque un producto vendible puede no tener composición.

| Clasificación vigente | IsIngredient | HasIngredients | IsCombo |
| --- | --- | --- | --- |
| Insumo sin composición | true | false | false |
| Insumo elaborado con receta e inventario propio (compatibilidad existente) | true | true | false |
| Producto vendible sin composición | false | false | false |
| Producto vendible con ingredientes | false | true | false |
| Producto vendible combo | false | false | true |

Los indicadores de Products son una proyección mínima para filtros. Catalog los
actualiza desde la versión de composición aceptada dentro de la misma transacción
que guarda sus líneas, tanto en Guardar producto como en publicación de receta;
no los recibe como decisiones independientes del navegador. La validación y
escritura se comparten por el propietario canónico, sin reglas distintas para
ambas entradas. Se refuerza en esquema que no sean verdaderos al mismo tiempo;
la fila y la versión de composición quedan protegidas frente a cambios concurrentes.

Agregar el primer componente activa el indicador correspondiente; modificar
cantidades lo conserva; quitar el último o deshabilitar la composición vigente
lo desactiva. Cambiar de Ingredientes a Combo actualiza ambos de forma atómica.
Los borradores sin guardar no cambian Products. Desactivar el producto no borra
su composición ni su historia. El backfill usa solo la última versión vigente
y su contenido, nunca la existencia de una receta histórica cualquiera.

Los filtros del catálogo se aplican por estos campos en SQL antes de contar y
paginar, sin cargar listas ni ejecutar EXISTS/GET por producto en la interfaz.
Los contratos/bootstrap/deltas solo exponen los indicadores como derivados,
con compatibilidad para clientes antiguos y sin permitir que estos los pisen.
Los reportes históricos proyectan la clasificación de la venta cuando la
necesiten; no consultan los indicadores actuales para reclasificar documentos.
Estos campos se incorporan junto al guardado de composiciones y sus consumidores,
no como columnas huérfanas con defaults mientras falta implementar Combo.

La regla de la tabla siguiente se aplica también a Combo: con stock propio sale
solo el padre; sin stock propio sale únicamente la composición resuelta. Se
reutilizan handler documental, resolución de demanda y writer de inventario,
validaciones por conjunto, costo reconocido, orden y replay idempotente. Nunca
se aplican una descarga por receta y otra por combo al mismo renglón. Las
restricciones actuales de canales siguen vigentes hasta tener soporte de esa
composición en el canal; configurar un combo no habilita una venta con consumo
cero ni una segunda ruta de inventario.

La regla anterior de que todas las composiciones se integran únicamente con
ingredientes se conserva para Ingredientes y se amplía expresamente para Combo.
La ampliación no habilita por inferencia composiciones anidadas: un terminado
con receta que no maneje stock propio necesita resolver su composición, no
ignorarlo. Esa frontera (incluido combo dentro de combo) debe quedar resuelta
antes de permitir ese caso y no se entrega como soportada por existir una lista.
En este slice los miembros requieren inventario propio: Ingredientes exige
`IsIngredient=true`; Combo exige `IsIngredient=false` e `IsCombo=false`.
Un terminado elaborado con receta sí puede ser miembro de un combo cuando
controla su propio stock; esa venta consume su saldo y no expande su receta.
No se aceptan combos dentro de combos ni componentes que requieran expansión
recursiva de inventario.

El costo comercial de la ficha será la suma de cantidades por precios costo con
IVA de sus componentes (fuente expresamente confirmada por el usuario), según
la decisión de Pricing del 2026-11-04. Queda bloqueado para edición manual
mientras exista composición vigente no vacía. Para Combo el impuesto de venta
del padre es obligatoriamente 0 %; para Ingredientes se selecciona del catálogo
el impuesto aplicable, incluido consumo. El margen se conserva y los cambios
preparan precios para revisión, sin publicación automática. No sustituye el
costo real reconocido del consumo ni revaloriza inventario por cambiar un precio.
La decisión de Pricing conserva la autoridad sobre margen, impuestos, redondeo,
preparación, publicación y propagación de dependencias.

No hay casilla de sincronización de precios: costo bloqueado, preparación
automática y publicación manual. Crear un producto con composición conserva
precio público cero y sin publicación, fuera del catálogo vendible, hasta que
Pricing lo publique. El bootstrap y los deltas incorporan `HasIngredients` e
`IsCombo` por el stream de catálogo existente; no se agrega un sincronizador.
La migración clasifica la última versión de recetas existentes y notifica solo
los cambios de clasificación. Antes de desplegar se deben validar sus costos
de componentes e impuestos: la clasificación histórica no prueba que esas
preparaciones comerciales anteriores ya hayan sido recalculadas.

| Producto | Al facturar |
| --- | --- |
| `ManageStock=true`, con o sin receta | Descontar solo el saldo del producto terminado; la receta no descarga componentes en esta venta. |
| `ManageStock=false`, con receta publicada válida | Descontar solo las cantidades de los ingredientes de la receta. |
| `ManageStock=false`, sin receta | No descontar inventario; conserva el comportamiento actual de productos no inventariables. |

No hay modo adicional ni dos interruptores independientes. Los ingredientes pueden seguir controlando su propio stock para compras y otros movimientos. Al enviar una incorporación a comanda se guarda su modalidad `ManageStock` y la versión de receta aplicable. Si `ManageStock` cambia mientras esa incorporación está abierta, la facturación y la confirmación de pérdida se detienen hasta restablecer la modalidad enviada; la recepción y el procesamiento de la factura vuelven a comprobarla para cubrir cambios concurrentes. Cambiar una receta conserva la versión enviada. Así no se producen dobles salidas ni ventas sin el inventario esperado.

**Consumo compartido acordado el 2026-11-05:** esta regla de inventario aplica a
Venta directa web, Tiendas web, Restaurante web y Venta directa en caja local.
Tiendas y Restaurante no habilitan enrolamiento para trabajar sin conexión.
La venta conserva producto y cantidad en el contrato de facturación existente;
no decide ni envía qué componentes descargar. `SqlPosSaleDocumentHandler`
resuelve los movimientos mediante `inventory.ProductConsumption` y los entrega
en un lote al mismo `SqlInventoryLedgerWriter`.

Al aceptar el trabajo del motor, `DocumentProcessingPayloads` conserva solamente
línea, modalidad de inventario y referencia a la versión publicada de las líneas
con composición. No duplica sus componentes ni agrega datos a la factura pública
o a su hash. Una línea sin composición no añade ese dato interno. Restaurante
conserva la versión de la incorporación; Venta directa y Tiendas fijan la vigente
al aceptar la venta. Una venta Edge desconectada fija esa referencia cuando el
servidor la recibe al sincronizar. Publicar otra receta no cambia un trabajo ya
aceptado ni repite su consumo. Cambiar la modalidad o las unidades requeridas por
un trabajo pendiente se rechaza desde el catálogo, dentro de su transacción.

La disponibilidad usa la misma resolución: cantidad vendida por cantidad de cada
componente, sumando demandas compartidas de la venta. Cada línea requiere todos
sus componentes cuando la bodega prohíbe negativos; se vuelve a comprobar antes
de aceptar el cobro. Sin conexión no se promete conocer el saldo del servidor;
el hecho local confirmado conserva el orden y la política del motor al sincronizar.

El costo reconocido y la versión quedan en `SalesDocumentLines`. La tabla histórica
`sales.RestaurantRecipeConsumptionLines` se reutiliza para el detalle de consumo
de todos los canales, vinculada a esa línea de venta; no aparece otro kardex ni
otra tabla de trabajos. El campo de costo de `RestaurantCheckoutLines` conserva
su proyección compatible y el mismo writer. Se enriquecen sólo los trabajos
anteriores aún pendientes; las ventas completadas no se reinterpretan.

La aceptación agrega una lectura SQL por conjunto para fijar referencias y, si
corresponde, leer saldos bloqueados. `InventoryDemandResolver` multiplica y agrupa
esa demanda; SQL entrega hechos, sin otra fórmula de disponibilidad. Captura,
validación completa y disponibilidad del dispositivo mantienen una consulta por
lote, independiente del número de componentes. Las líneas, sus costos reconocidos
y el detalle de componentes se persisten en un único comando SQL de la
transacción existente, sin una escritura adicional por línea. El procesamiento mantiene el
umbral local de dos segundos; se mide separado de emisión, impresión y builds.
El esquema y el motor se actualizan juntos. Antes de volver a un motor anterior
deben terminar los trabajos nuevos de composiciones: ese binario no interpreta
las referencias internas de versión 2 y podría omitir componentes. No se borra
el dato histórico ni se recalculan ventas completadas durante un rollback.

### Producción mínima en un paso

V1 permite **Producir** un producto terminado con `ManageStock=true` y receta publicada: el operador elige sede, bodega y cantidad terminada, revisa los ingredientes calculados con la versión vigente de la receta y confirma. La operación congela producto, receta, cantidades, unidad, usuario y hora. El motor documental y el writer de inventario existentes procesan como un único hecho idempotente la salida de ingredientes y la entrada del terminado en esa bodega; el costo del terminado procede del costo reconocido de los ingredientes, sin entrada gratuita ni doble descarga al facturar. Se valida disponibilidad y concurrencia con la política de inventario vigente, y el documento conserva su vínculo con ambos lados del kardex y la contabilidad que corresponda. Confirmar dos veces la misma operación no duplica stock; una corrección posterior usa reversión/movimiento autorizado y auditado, no edición del kardex.

Es una operación manual de producción por cantidad, no se activa por vender, abrir mesa o enviar comanda. La venta de ese terminado descarga únicamente sus existencias propias según la tabla anterior. Un producto `ManageStock=false` con receta no usa producción: descarga ingredientes al facturar. Un producto `ManageStock=false` sin receta no mueve inventario. La receta puede existir en el terminado con stock, pero no se consume nuevamente en la factura. No se reutiliza la conversión por familia como si fuera receta; se extiende el tipo de operación y el procesador de inventario canónicos, sin motor, cola o writer paralelos. La ampliación de octubre permite que un ingrediente inventariable tenga su propia receta: primero se produce ese ingrediente en una operación independiente y luego se usa en la receta del plato. El sistema impide ciclos y muestra el inventario requerido para cada operación. Siguen fuera de alcance la programación, estados de fabricación, rendimientos parciales y costos de mano de obra/indirectos.

### Momento elegido para V1

**Descontar al procesar la factura aceptada, tanto preparados como directos.** Capturar/enviar/Empezar/Listo/Entregado/Imprimir no reserva ni mueve inventario. Única excepción: recurso ya preparado que se cancela antes de facturar, cuya pérdida se registra por §9 y se excluye del consumo facturado.

Descontar al iniciar cocina se descarta para esta versión: requeriría consumo parcial previo, stock en proceso, liberación/reclasificación y distinguir en factura lo ya aplicado. No se añade un flag “ya consumido” al endpoint ni un motor de comandas para descontar inventario.

Disponibilidad de captura consulta InventoryBalances según terminado o ingredientes. Es orientativa: mesas abiertas no reservan y pueden competir por stock. Antes de aceptar factura se aplica validación/resolución de existencias canónica. Procesar un hecho ya aceptado conserva orden y política de negativos vigentes; no introducir un rechazo tardío contrario al motor.

Costo reconocido por SqlInventoryLedgerWriter en su secuencia, con InventoryValuationCalculator. Costo del plato por receta es suma de sus componentes valorados; no precio de menú ni otra fórmula UI. Guardar asignación de cantidades/costo reconocido por detalle aunque el writer consolide movimientos de ingredientes. PosSaleLineContract ya exige DocumentUnitCost: el valor de aceptación usa la valoración vigente y se congela para contrato/idempotencia, pero el costo reconocido final se toma del movimiento procesado, **sin mutar después el payload aceptado ni su hash**. En la misma transacción operacional se vinculan movimientos de componentes y costo real a la línea de venta; contabilidad y reporting canónicos consumen esa fuente confirmada en restaurante, evitando margen ficticio por costo cero del terminado o costo provisional. Los documentos normales conservan su fuente actual. Precisión/redondeos canónicos con residuo determinista. V1 no capitaliza mano de obra/indirectos mediante recetas; siguen sus gastos actuales.

La adaptación de receta se resuelve desde la referencia interna del trabajo documental; restaurante conserva además el origen gastronómico. Cambiar la receta después no modifica el costo histórico ni los consumos confirmados. Las devoluciones y pérdidas conservan sus propietarios y reglas vigentes.

## 8. Estaciones, comandas, push e impresión

### Configuración única

**Producto → Estación → Configuración de comanda → Virtual / Física / Ambas**.

Estación: nombre, negocio, orden, activación, preparación/retiro y objetivo de tiempo. El código técnico se conserva por compatibilidad, se genera desde la identidad estable para altas nuevas y no se pide ni muestra en el formulario o la tarjeta. El producto mantiene una sola ficha ProductId por tenant; su estación es una **asignación operativa ProductId + BusinessId**, sin copiar producto, precio o categoría ni cambiar las demás sedes. Nombre corto de comanda puede ser de esa asignación. Categoría facilita asignación inicial, pero se persiste destino por negocio/producto. **Sin asignación, la incorporación es Directa:** no tiene botón de envío, se ajusta o retira antes de cobrar y se factura junto con el resto de la mesa. Una ruta configurada cuya estación/comanda esté inactiva sigue siendo un error de configuración y bloquea el envío; no se transforma silenciosamente en Directa. La clasificación se congela al incorporar para que cambios posteriores de ruta no modifiquen el destino de una venta abierta.

Comanda de estación: nombre, estación, modalidad, accesos/dispositivos, aviso y vínculo a equipo/perfil de impresora. Una activa por estación/negocio. El servidor guarda la identidad del equipo enrolado y la clave del perfil de comanda; el nombre Windows de la impresora, ancho 58/80 mm, copias, corte y plantilla pertenecen a la configuración local de Printing de ese equipo. `PosPrinterConfigurationStore` conserva facturas, pedidos y perfiles de comanda por clave, sin reinterpretar sus campos existentes. **Nueva estación y Editar estación usan un único formulario** para nombre, tipo, meta, activación, comanda y salida. Al elegir Solo impresora o Pantalla e impresora aparecen siempre equipo, impresora Windows, ancho, copias y corte. No se exige coincidencia entre el equipo asignado y el actual para mostrar o elegir impresora. La lista y el perfil Windows se leen y guardan mediante el adaptador local disponible y el store existente; cambiar el equipo asignado no oculta ni limpia la selección. El destino conserva el equipo que seleccionó el usuario, sin reasignarlo automáticamente. La autorización y la identidad de recepción no cambian. La clave interna es estable por estación y no se solicita al usuario. Los periféricos generales de venta directa no administran comandas. Cambiar impresora no exige editar productos.

Tipo y salida se cargan desde `reference.Options`, catálogos `restaurant-station-kind` y `restaurant-command-mode`, y se validan activos en `RestaurantMasterService`. El formulario reutiliza los comandos actuales de Sales y Printing, sin endpoint, tabla ni writer alternativo. El alta acepta la comanda virtual por defecto en la transacción existente; solo consulta su versión si el usuario cambia ese valor inicial. El vínculo físico se escribe después de guardar la impresora local. Son fronteras distintas: un error posterior conserva los resultados aceptados y explica qué etapa falta, sin repetir el alta ni la configuración local ya aceptada. Si se modifica comanda y se desactiva la estación, la desactivación se aplica al final para respetar la validación canónica de estación activa. En una estación ya inactiva los campos de comanda se habilitan al reactivarla.

El formulario distingue la consulta en curso, una conexión local ausente o fallida y una lista vacía de Windows. En los tres casos el selector de impresoras queda inactivo. «Actualizar impresoras» repite la consulta local por acción explícita. La edición verifica que la impresora que se va a guardar siga disponible. El equipo y perfil previamente asignados se conservan al editar otros datos de la estación.

Presupuesto de este formulario: página visible de hasta 100 estaciones; una lectura inicial, una lectura de comanda al abrir edición y opciones compartidas en caché. Editar reutiliza las respuestas autoritativas sin releer comanda. El alta o cambio de nombre hace una única lectura adicional de la página visible: la respuesta individual no determina su pertenencia al orden SQL `SortOrder,Name,StationId`; no invalida otras páginas. Cambios sin alterar ese orden actualizan la caché directamente. Impresión consulta por conjunto las impresoras locales y perfiles al habilitar salida física. No hay consultas por tarjeta, sondeo ni lectura de vistas ocultas. Objetivo local del alta virtual: menos de 1 s sin compilaciones o diagnóstico concurrentes; el recorrido real inicial registró 490 ms hasta cerrar el formulario, HTTP 201, con edición posterior HTTP 200 en estación y comanda. Las pruebas de navegador comprueban cantidades de viajes y ausencia de escrituras duplicadas ante fallo de la comanda. La impresión física en hardware se valida separadamente.

**Verificación local del formulario unificado, 2026-11-06:** build SQL y backend sin errores/advertencias, build de producción del administrador y lint de archivos afectados aprobados. `RestaurantMasterTests` y `AzureWebPubSubSynchronizationGatewayTests`: 10/10. Navegador: 11/12 en la ejecución conjunta; la aserción restante esperaba una segunda lectura de comanda que la caché compartida evita, se corrigió a una lectura y su repetición pasó 1/1. Se verificaron captura de Tiendas, ojo de familia, encabezado único, creación/edición, errores explícitos, salida física/ambas y ausencia de escrituras repetidas al fallar el vínculo. Contra API y SQL reales, el recorrido final registró alta HTTP 201 en 555 ms, edición de estación/comanda HTTP 200 y desactivación/reactivación con cambios de comanda HTTP 200, respetando su orden y sin lecturas posteriores a las escrituras de comanda. Se inspeccionó el formulario en escritorio y 390×844.

Auditoría del diff completo: Sales sigue siendo propietario de estaciones y comandas; Printing conserva el perfil físico y el gateway existente conserva los grupos de sincronización. Sin nuevo motor, tabla, cola, contrato de facturación, permiso ni dependencia. Se revisaron alcance tenant/sede, autorización, versiones y errores parciales; la identidad de alta se conserva y las respuestas aceptadas se reutilizan. Consultas acotadas por página o conjunto, sin I/O por tarjeta, invalidación general ni polling. Las opciones de tipo/salida proceden de los dos catálogos canónicos; 58/80 mm son capacidades técnicas cerradas del renderer/host existente, no un maestro comercial alternativo. Los registros conservan códigos previos y la reversión del frontend puede seguir usando los mismos contratos. Las pruebas locales no acreditan la impresión física en hardware ni el retorno de autorización móvil en DEV.

La impresión es opcional por estación: la comanda virtual siempre se conserva y el receptor solo crea trabajo físico si hay equipo/perfil activo para esa estación. La falta de impresora no bloquea el envío ni abre un diálogo de impresión en POS o tablet. La salida automática usa el receptor Windows autorizado en segundo plano; el navegador no llama a `window.print()` ni muestra una vista previa al recibir comandas. Las observaciones se congelan por incorporación y se imprimen debajo de su producto respectivo; cantidades con indicaciones distintas mantienen líneas separadas.

Un producto sin estación no genera comanda ni impresión. Si el negocio necesita aviso de retiro/entrega para ese producto, le configura explícitamente una estación de retiro. Estación inactiva/sin comanda bloquea envío con error visible; nunca fallback a Cocina. Nuevo destino/perfil aplica a nuevos envíos; pendientes se reasignan explícitamente con auditoría.

**El mesero no elige estación al enviar.** La asignación Producto + Sede determina Cocina, Barra o retiro. La línea Pendiente muestra su destino; la línea Directa muestra **Sin comanda** y no participa en Enviar pendientes. Una excepción de ruta requiere acción administrativa explícita y auditada, no un selector ordinario en caja. El envío congela estación y configuración de cada incorporación para que una edición posterior no redirija ni reimprima esa ronda.

### Ronda y estados

Una tarjeta por mesa/ronda/estación, con número grande, tiempo, mesero, cantidades y notas/modificadores. Pantalla y tirilla comparten ID/contenido; acuses de salida no son estado de preparación.

**Enviar pendientes** captura la versión de cuenta y las identidades/cantidades todavía pendientes en **un comando idempotente y transacción única**: cambia esas cantidades a Enviadas, crea una ronda y sus tarjetas por estación y registra auditoría/outbox. Si falla la validación de cualquier destino, autorización o versión, no se envía ninguna estación; la interfaz conserva el pendiente y explica cómo resolverlo. Un doble toque, respuesta perdida o reintento con la misma identidad de operación devuelve el resultado original; nunca genera una segunda comanda. Una nueva captura mientras otra persona envía provoca actualización/conflicto visible, no inclusión silenciosa en la ronda anterior. Enviar este producto usa la misma regla con alcance a una línea; no copia ni reenvía cantidades ya enviadas. El acuse indica, por ejemplo, **Cocina · 3 / Barra · 2**. Si el resultado es incierto, se consulta/recupera el recibo antes de permitir otro envío o abandonar la mesa; no se presume fracaso ni se repite con otra clave.

Preparación: Pendiente → En preparación → Listo → Entregado. Directo: Por entregar → Entregado. Cantidades parciales 2/3, sin avanzar más de lo pendiente. Cancelación usa §9; no borrado silencioso. Vista Todas exige coordinación; cada estación lee/muta solo lo autorizado.

Tarjetas de bajo brillo, contraste, jerarquía mesa/productos/notas/tiempo/acción y botones 56 px. Nueva llegada con transición 200–350 ms; no cambiar posición durante toque, destellos o animación perpetua. Movimiento reducido elimina desplazamiento y conserva señal textual.

**Comandas sin efecto físico no crean DocumentProcessingJobs.** Sales acepta ronda/estados, recibo, auditoría y outbox en transacción; sincronización distribuye. No KitchenWorker, RestaurantEngine ni cola propietaria. Solo factura/pérdida u otros efectos físicos usan motor operacional; reclasificaciones financieras usan Accounting.

### Push y audio

Extender streams/gateway/dispatcher/outbox existentes de acuerdo con la [decisión push](../decision-pos-sync-push-sin-polling.md). El aviso de comanda tiene grupo propio por tenant/sede: un operador con solo `restaurant.commands.read` no se une al grupo general del POS. El aviso no contiene líneas ni datos de la mesa; la lectura y las acciones requieren permisos en la API y el tablero filtra por estación. El aviso invalida la consulta y la vista recupera el estado al abrir, reconectar, reanudar o recibir notificación, sin HTTP periódico. Backoff de reconexión del socket no es sondeo de pedidos.

Notificación duplicada no crea tarea, impresión o sonido. Pitido de dos notas, volumen/silencio/prueba por equipo, Activar sonido por gesto cuando el navegador lo requiere. Recuperación histórica sin ráfaga de tonos; entradas nuevas agrupadas si llegan juntas. Tablet suspendida no garantiza sonido: recupera al reanudar. Mostrar conexión/última actualización/pendientes; no vacío engañoso.

**Excepción de reconexión de comandas:** la política compartida detiene el WebSocket tras cuatro fallos, pero este tablero debe recibir nuevas comandas sin refrescar aunque el servidor tarde más en volver. Solo mientras la pestaña está visible y el equipo declara conectividad, conserva intentos exclusivos de apertura del socket con los cuatro retrasos compartidos y después un máximo de 30 segundos entre intentos. No hace consultas HTTP periódicas ni reintenta una mutación o impresión. Se detiene al ocultar/desmontar la vista o perder conectividad; al reabrir el socket consulta una vez el estado autoritativo. El riesgo es mantener una negociación de conexión cada 30 segundos durante una caída prolongada; se acota a una pantalla visible y se evita concurrencia. Retirar esta excepción cuando el canal compartido ofrezca recuperación automática equivalente sin interacción ni sondeo de datos.

### Papel y receptor

Computador autorizado con impresora Windows USB/red y componente de impresión Auraly ejecutándose. Tablet no hace de puente. No exige sesión financiera de cocina; sí identidad técnica y autorización de destino. Esta recepción de comandas es extensión del adaptador de impresión, aislada del enrolamiento/preparación y envío de facturas de la caja local. No cambia sus rutas ni su proceso comercial.

Un receptor primario reclama por lease con identidad origen/ronda/estación/revisión/destino/copia en el almacenamiento/outbox actuales; dos tablets no imprimen dos veces. Respaldo mediante reasignación exclusiva auditada. Impresión no se dispara por renderizar tarjeta. Dispositivo debe estar online para reclamar; lo ya entregado a Windows puede terminar desconectado.

Estados de salida: Pendiente, Aceptado por receptor, Entregado al sistema de impresión, Fallido, Resultado incierto. Spooler no prueba papel físico. Incertidumbre requiere revisión/reimpresión explícita marcada Copia; no retry físico ciego. Fallo de papel no borra tarjeta ni repite factura/stock.

Reutilizar [impresión POS](pos-printer-configuration-design.md), PosPrinterConfigurationStore y PosPrintTemplateCatalog. Pantalla y tirilla identifican la estación, la fecha y hora de llegada y el mismo número corto derivado del identificador de la comanda. Las comandas de mesa identifican la mesa. Solo las comandas originadas en el pedido del enlace público muestran modalidad, consecutivo del pedido y los datos capturados de nombre, teléfono y dirección cuando estén disponibles. La lista y el detalle de Pedidos presentan la modalidad y la dirección de esos pedidos en sus lecturas habituales. La impresión conserva actor, productos, cantidades, modificadores y correcciones de acuerdo con su origen; la comanda no incluye precios fiscales ni abre el cajón. Precuenta y factura mantienen propósitos propios. Reimpresión usa versión congelada.

Windows directo para automático; BrowserPreview manual y File diagnóstico. Adaptador actual invoca Auraly.Desktop en contexto Windows compatible: proceso disponible e impresora probada. No prometer sesión 0, equipo dormido o sesión Windows cerrada. No agregar servicio/worker propietario de impresión.

## 9. Cancelación, pérdida y contabilidad

### Investigación y decisión

Fuentes oficiales consultadas el 2026-09-10, con contexto colombiano. [IAS 2, IFRS Foundation](https://www.ifrs.org/issued-standards/list-of-standards/ias-2-inventories/) establece reconocimiento como gasto de pérdidas de inventario cuando ocurren. Aplicación de diseño: plato preparado cancelado y descartado genera pérdida al costo registrado, no por precio de menú. Cuenta específica según perfil contable del negocio; no código universal impuesto por esta norma.

El [Estatuto Tributario, art. 64](https://normograma.dian.gov.co/dian/compilacion/docs/estatuto_tributario.htm#64) condiciona disminuciones fiscales y soportes; una cancelación no es automáticamente deducible ni toda pérdida es obsolescencia. El [art. 486](https://normograma.dian.gov.co/dian/compilacion/docs/estatuto_tributario.htm#486) prevé ajustes de IVA descontable por pérdidas con condiciones/excepciones. Registrar evidencia para revisión tributaria, sin aplicar deducibilidad, porcentajes o IVA automáticamente por cancelar.

La [doctrina unificada DIAN, §3.1.7](https://normograma.dian.gov.co/dian/compilacion/docs/concepto_tributario_dian_0000106_2022.htm) distingue anulación de operación y falta de pago; las correcciones de factura usan nota/caso de uso según tipo y estado. No borrar factura ni reutilizar número.

### Regla y flujo

**Un plato preparado cancelado y sus ingredientes no regresan al inventario disponible.** Separar retiro del cobro y disposición física. No cargo automático a mesero/cocinero/nómina.

| Situación | Resolución | Efecto |
| --- | --- | --- |
| Error antes de enviar y sin preparar | Editar/quitar con auditoría. | Sin stock ni pérdida. |
| Enviado, estación confirma No preparado | Solicitud, confirmación de estación y autorización de corrección enviada. | Sin salida/reposición; retirar cobro y avisar cancelación. |
| Preparado/consumo irreversible, sin factura | Cantidad perdida, motivo, confirmación y aprobación supervisora. | Retirar cobro; baja única de ingredientes o terminado y gasto al costo. |
| Preparación parcial | Estación informa componentes realmente usados, supervisor valida. | Baja solo lo consumido; el resto nunca salió. No inferir un porcentaje uniforme de receta. |
| Preparado, factura aceptada | Cajero tramita devolución/nota sin reposición. | Corrección financiera/fiscal y reclasificación del costo original; cero movimientos adicionales de stock. |
| Rehacer | Pérdida/reproceso y nuevo intento vinculados. | Una unidad cobrable; registrar recursos extra una sola vez, según momento descrito abajo. |

Solicitud sobre enviado coloca Cancelación solicitada; bloquea transiciones incompatibles de esa cantidad hasta resolución. No suponer No preparado porque pantalla muestre Pendiente. Virtual: estación confirma realidad; papel: supervisor registra confirmación obtenida de cocina sin fingir acuse digital. Concurrencia con Empezar/Listo exige reconciliación por versión y realidad física.

Retirar preparados antes de factura exige aceptar duraderamente su efecto de pérdida; la cuenta muestra incidencia pendiente hasta resultado. Si hay faltantes contables/físicos, conservar hecho y resolución canónica, sin inventar entrada compensatoria ni perder incidente. Cancelación total cierra sin factura una vez resueltos efectos y salida. Historial sobrevive al borrador.

Plato consumido/entregado y cliente no paga no es desperdicio por definición: continuar cobro/cartera autorizado; no anular venta ficticiamente. Cortesías, donación/autoconsumo no se disfrazan de pérdida. Producto directo intacto solo puede reponerse por devolución estándar si se verifica vendible; jamás por inferencia para preparados.

### Integración antes y después de factura

Antes de factura: reutilizar **Damage** del módulo Inventory. Su modalidad actual lleva avería a AVE a valor cero; agregar disposición tipada **Destrucción/consumo irreversible**, salida definitiva sin entrada a AVE ni otra bodega. Avería normal mantiene su default y comportamiento. No almacenar carne cocinada como carne cruda en AVE.

La ruta actual de `SqlInventoryOperationProcessor.LockBalancesAsync` lee un saldo por producto/bodega. Extender Damage para pérdidas gastronómicas exige **corregir esa lectura por lote dentro del mismo slice** y conservar orden de bloqueos; no añadir una consulta por ingrediente ni invocar una operación separada por cada componente. Una regresión cuenta consultas con recetas de distinto tamaño y verifica resultado y costo contra el writer canónico. Las averías normales deben conservar su tratamiento AVE.

Sales acepta cancelación/snapshot/aprobación/auditoría y fuente Damage en transacción mediante contratos enlistados de los propietarios; ninguna tabla tiene dos writers. Damage usa DocumentProcessingJobs → handler/processor → writer actuales. Modalidad receta baja componentes congelados; modalidad terminado baja unidades del terminado. La factura excluye cantidades canceladas. Accounting recibe la señal canónica, nunca se escribe asiento desde cocina.

Después de factura: **reutilizar `SalesReturn` con `InventoryDisposition=NotReturned`**, que no genera entrada física; no crear otra disposición equivalente. El servicio anterior aceptaba solo `Sellable`: habilitar `NotReturned` exclusivamente con el motivo tipado de cancelación de preparado y con cada línea verificada contra el origen gastronómico de la factura. Una venta normal conserva su devolución `Sellable`; no se habilita un nuevo tipo de devolución normal ni se altera su asiento. La solicitud conserva cantidad comercial corregida y cantidad física retornada cero. Para este caso gastronómico, el mismo propietario contable toma el costo reconocido y confirmado de la venta original y contabiliza una única reclasificación débito pérdida/crédito costo de ventas, además de la corrección financiera/fiscal ordinaria; cero entradas de stock y cero Damage adicional. La cantidad y costo reclasificados se vinculan a la línea original y se limitan por los parciales ya corregidos, con residuo de redondeo determinista en el último parcial. Esperar al costo original confirmado si sigue pendiente, sin bloquear o repetir el efecto comercial ya aceptado.

Rehacer antes de factura: Damage consume intento fallido; una nueva incorporación, enlazada a la cancelación aprobada, se envía como otra ronda y la factura consume solo el reemplazo. El vínculo es único por cancelación, conserva producto, unidad, cantidad y precio comercial del intento retirado, pero usa la receta/stock vigente del nuevo intento. Después de factura: venta original conserva ingreso/costo, y consumo adicional del reemplazo se reconoce con motivo de reproceso por el propietario de pérdidas cuando se realiza. No registrar dos pérdidas por el mismo exceso de consumo ni otra factura al cliente. Autorizar rehacer no equivale a consumir: confirmar realización/consumo irreversible con evidencia.

### Asientos ilustrativos y soporte

Ejemplo: precio $30.000, costo registrado $10.000; impuestos omitidos solo para explicar costo.

- Preparado cancelado antes de factura: débito Pérdida por alimentos preparados $10.000 / crédito Inventario $10.000. No ingreso, caja ni pérdida por $30.000.
- Después de factura y baja ya reconocida: débito Pérdida por alimentos preparados $10.000 / crédito Costo de ventas $10.000, más corrección financiera/fiscal de venta por importe procedente. No debitar ni volver a acreditar Inventario.
- Reembolso, si procede, pertenece al cajero y al flujo financiero actual; no a estación.

Política elegida para descarte. Accounting resuelve DamagedInventoryExpense, cuentas y centro de costo desde configuración; etiquetas por motivo pueden identificar pérdida gastronómica. No códigos PUC/tasas quemados. Con/sin libro mayor mantiene el modo canónico congelado; error contable no reaplica stock.

Soporte: origen, mesa, ronda/incorporación, cantidades solicitadas/canceladas/preparadas, receta/componentes, bodega, costo y referencia de valoración, motivo BusinessReasons, disposición, actor/confirmación de estación/aprobador, fechas y documento de pérdida/corrección. Adjuntos y revisión contable/fiscal según caso. Aprobación operativa no sustituye acta/firmas tributarias: permitir anexarlas en el historial. Reporte distingue valor retirado del cobro y costo perdido; no etiqueta pérdida como deducción aprobada.

## 10. Menú digital público por QR

### Experiencia del cliente

Cada sede con carta publicada tiene un enlace público estable para imprimir como QR. Abre la carta de esa sede en el navegador del celular, sin instalar app, login o datos personales. El enlace de pedidos comparte la misma configuración, permite elegir entre las sedes que tienen asignada esa carta y aplica los precios de la sede elegida.

Desde **Enlaces y QR**, una misma configuración publicada genera el enlace del menú y su QR para consulta en la sede, además del enlace general de pedidos. Ambos accesos pueden estar activos al mismo tiempo y resuelven la misma selección de productos y precios. El acceso de consulta abre la ficha del plato. El acceso de pedidos habilita el carrito en las sedes con recepción activa. En el enlace general, un modal muestra las sedes activas con carta publicada y deja la portada de la carta desvanecida detrás. El navegador consulta los productos únicamente después de seleccionar la sede. La consulta de sedes se resuelve en el mismo viaje que la carta, con una proyección por conjunto. Elegir la sede del enlace reutiliza esa respuesta.

**Sedes que usan esta carta** permite asignar el contenido de la sede principal a una o más sedes. Cada sede conserva un único código público y puede usar una sola carta. La asignación referencia la carta principal, que conserva los productos, adicionales, portada y publicación. El precio y la recepción de pedidos se resuelven en la sede que se abre. Para editar una carta vinculada se requieren permisos sobre sus sedes. El guardado conserva las asignaciones cuando un cliente anterior omite el campo y rechaza una sede que ya tiene otra carta. Al quitar una sede vinculada, se desactiva su publicación y se conserva su código para los pedidos ya registrados.

**Única jerarquía visible: Categoría → Productos.** Pescados, Carnes, Pastas, Bebidas y Postres son ejemplos. Sin líneas, grupos, subgrupos ni familias. Reutilizar categoría del producto, corregida en Productos; no otra taxonomía o catálogo público de productos.

Diseño móvil: marca/logo/sede y portada opcional compactos, categorías accesibles inmediatamente, primera categoría abierta y búsqueda por nombre/descripción. Categorías con desplazamiento horizontal y alternativa Ver categorías. Tarjetas con foto, nombre, descripción breve, precio final y moneda; tocar abre ficha con foto amplia, descripción completa y presentaciones/precios existentes. Volver conserva categoría y posición. Escritorio amplía columnas. Dos estilos configurables: **Carta fotográfica** y **Carta compacta con miniaturas**, mismo contenido/orden. Acento/portada de marca con contraste validado. Sin imagen, tarjeta limpia; no foto falsa.

Agotado se muestra cuando existe indisponibilidad comercial declarada, sin publicar stock exacto. Ocultar categorías vacías, ingredientes, inactivos y productos sin precio publicable; los últimos generan incidencia administrativa, no precio cero inventado. Favoritos del POS no crean categorías públicas adicionales.

Animaciones: cambio de categoría 180–250 ms, ficha/imagen 200–300 ms, respuesta al toque y entrada breve de tarjetas visibles. Sin carrusel automático, vídeo automático o movimiento perpetuo. Movimiento reducido conserva toda la interacción sin desplazamientos. Imágenes responsivas, primeras prioritarias y resto lazy, espacio reservado sin saltos. Controles de 48 px, foco, lector de pantalla, zoom de texto y lectura fluida desde 320 px.

V1 es **solo consulta**: sin carrito, pedido, pago o acceso a mesa/factura. El QR contiene únicamente URL pública, no token/usuario/cuenta. Es distinto del QR de precuenta para operadores.

### Configuración, publicación y seguridad

Ruta Configuración → Restaurante → Menú digital: habilitar, negocio, alias/enlace, marca/estilo, orden de categorías/productos, preview móvil y descargar QR. Productos mantiene categoría, nombre, imagen y precio; merchandising incorpora **Mostrar en menú digital** y descripción comercial pública cuando la interna no sea apta para publicación. No capturar el precio otra vez. Publicar por primera vez exige revisión explícita de selección/textos/precios; productos nuevos no se hacen públicos por crearlos.

Consulta y pedidos abren la carta en **Todos**, en el orden guardado de los productos. La carta y su vista previa usan el mismo filtro opcional de categoría y aplican la búsqueda antes de paginar. Al llegar al final de una página de **Todos** se solicita la siguiente.

La carta de consumo en mesa usa el precio actual de la sede, con importe final/moneda/impuestos canónicos; sin precios privados por cliente ni propina/cargos ocultos. Cambios publicados actualizan el menú versionado manteniendo QR; borradores no se publican. Precio horario usa reglas vigentes del motor y caché hasta siguiente cambio efectivo. No calcular precios/impuestos en frontend. Despublicar muestra Menú no disponible. Cambio de alias mantiene redirección controlada, sin reasignar la dirección vieja a otro tenant.

Catalog/merchandising posee selección/proyección; Organization resuelve tenant/negocio/alias, Branding y archivos conservan propietarios. Endpoint anónimo de solo lectura con DTO permitido: marca, categoría, nombre/descripción pública, imagen, presentación, precio final, moneda, disponibilidad comercial y revisión. Nunca costos, recetas, proveedores, márgenes, saldos, usuarios, mesas o cuentas. Scope resuelto desde publicación; parámetros no amplían visibilidad/tenant. Rate limit, caché por tenant/negocio/canal/revisión y ETag; contenido escapado, sin HTML ejecutable.

Invalidación canónica al cambiar publicación/precio, sin worker/cola nuevos. En páginas abiertas, gateway existente con suscripción pública limitada a revisión del menú, jamás a streams privados; recuperar al aviso/reanudar conservando posición. Cambio de carta avisa sin mover contenido durante un toque. Sin conexión, último contenido marcado desactualizado hasta revalidar; no promete precio vigente ni habilita POS offline.

QR descargable PNG/SVG y composición imprimible con nombre, Ver menú y URL legible. Generar QR real para URL configurada y probar escaneo; no QR decorativo. On-premise requiere dirección HTTPS públicamente accesible/autorizada o publicación pública existente: no exponer caja local ni prometer acceso celular a IP privada. Es condición de despliegue verificable. La maqueta es preview sin enlace público activo.

Referencias oficiales consultadas el 2026-09-10: [Sunday menú](https://sundayapp.com/digital-menu/) y [configuración](https://intercom.help/sundayapp-help/en/articles/12857479-how-to-create-a-digital-menu), [Menutech menú](https://www.menutech.com/en/features/digital-menus) y [URL/QR](https://help.menutech.com/article/1338-how-can-i-share-my-menutech-menu-via-chromecast-url-or-qr-code). Se toman marca/fotos, acceso sin app, categorías y enlace reutilizable. La propuesta Auraly usa el precio de la sede y modalidad y no adopta pedidos, traducción automática o IA de esos proveedores.

### Pedidos por enlace para domicilio y recogida

#### Captura y aceptación

Menú digital permite habilitar recogida y domicilio por sede. Ambas opciones empiezan desactivadas y requieren menú publicado, el WhatsApp de pedidos, una bodega de venta vigente y la bodega de reservas `PED`. La consulta de la carta sigue disponible al pausar la recepción. El formulario público admite productos fijos, grupos de adicionales y una indicación por renglón. El servidor valida cantidades y catálogo publicado por conjunto y cotiza con el motor comercial existente, aplicando las escalas sobre la cantidad acumulada del producto.

Los grupos pertenecen al plato. El editor aplica el borrador al pulsar **Aplicar** y descarta los grupos vacíos. El guardado del menú publica la selección. Un adicional puede ser un producto activo del catálogo con precio fijo vigente aunque esté fuera de los platos publicados. Solo se puede pedir como adicional si está autorizado en el grupo de un plato visible. Su precio y disponibilidad se resuelven en la sede del pedido.

Confirmar guarda la cotización y un pedido en la transacción del procedimiento de captura existente. El código del menú determina la sede. El identificador de envío y su hash están acotados a esa sede. Un reintento del mismo envío devuelve el número y el WhatsApp registrados, incluso con el menú pausado. Una cotización vencida devuelve el total actualizado para confirmación. El mensaje para la sede saluda e incluye el número en el propio enlace, seguido del contacto, la modalidad, la dirección de domicilio y el total de productos. El cliente decide enviarlo desde WhatsApp.

Pedidos distingue el estado pendiente de aceptación del cliente confirmado y de los estados que permiten facturar. El personal con permiso de revisión acepta en la sede del pedido. La aceptación valida la versión, conserva la bodega original y reutiliza la transferencia de reservas a `PED`. Si el producto o combo lleva inventario propio, reserva el terminado. Si se vende por composición, reserva sus componentes inventariables y guarda la versión aplicada en el renglón. La cancelación de un pendiente de aceptación no genera movimiento.

En el detalle de Pedidos, el personal con permiso de edición puede ajustar cantidades antes de aceptar y mientras el pedido público requiere revisión. Guardar conserva el estado y los precios capturados. Retirar el plato retira sus adicionales. Al reducir una línea con reserva, el excedente retorna desde `PED` a la bodega de origen en la misma transacción. El detalle de revisión muestra las cantidades pedidas, reservadas, disponibles y faltantes en la unidad del producto. Volver a validar aplica la política de la bodega y envía las comandas cuando la reserva permite continuar.

El formulario limita la captura a 40 renglones, 50 unidades por renglón, 200 unidades totales y 32 KiB por solicitud. La API limita por instancia las cotizaciones y los registros. El objetivo para un pedido de hasta 40 renglones es una respuesta de menos de un segundo en servidor con catálogo e inventario representativos. La cotización y confirmación ejecutan consultas por conjunto y cada una devuelve su propio resultado. La pantalla envía una solicitud al revisar y otra al confirmar.

Menú digital copia `/m/{código compacto}` para consulta y `/p/{código compacto}` para escoger la sede del pedido. Ambas rutas usan la misma carta y convierten el código a su identificador existente antes de consultar la API. El QR se genera con el enlace de consulta. Los QR y enlaces ya emitidos en `/menu/{código hexadecimal}` redirigen a la misma carta dentro del sitio, antes del login, con el código validado y sin consultar la API durante la redirección. La redirección se conserva mientras haya QR impresos o enlaces compartidos de esa versión. El enlace de WhatsApp usa `/p/{número}/{alcance compacto}`, devuelve la vista previa sin datos del cliente y abre el detalle con la autenticación y autorización actuales. Los enlaces no requieren escrituras ni lecturas adicionales de base de datos.

La ficha de sede incorpora el campo opcional **WhatsApp de pedidos** y **Bodega de venta para pedidos**. El contrato de actualización conserva los valores omitidos y permite borrarlos explícitamente. El número se guarda con `+` y dígitos ASCII, con prefijo internacional y sin separadores. La edición del WhatsApp está disponible en modo Restaurante y bar. La bodega se selecciona una vez creada la sede y debe estar activa, habilitada para venta y pertenecer a esa sede. El selector trae hasta 20 resultados por página con búsqueda en base de datos. El guardado de un cambio de bodega verifica su elegibilidad en una sola lectura, además de la escritura existente. Ambas columnas admiten nulos para aplicar el esquema antes de la API y conservar los valores al volver a binarios anteriores.

La configuración selecciona la bodega de origen del inventario. Mis rutas usa la bodega de la sede activa desde el contexto autorizado. El selector general lista las sedes que permiten los roles del usuario y abre la única disponible cuando corresponde. Cambiar de sede cambia el catálogo, las existencias y el alcance de la preparación local. La operación en curso conserva la bodega guardada cuando se creó. Los pedidos ya capturados sin conexión se sincronizan con su origen original. Configurar las sedes que usan Mis rutas antes de publicar el cambio de interfaz evita detener la captura. El contexto existente devuelve una sola proyección de bodega junto con cada sede autorizada.

Pedidos conserva la bodega de venta en `WarehouseId` y la de reservas en `OrdersWarehouseId`. Mis rutas y Guardar pedido usan el mismo comando. Al guardarlo o al aceptar un pedido público, se traslada a `PED` el inventario propio del producto terminado o del combo. Cuando el producto se vende por composición, se trasladan los ingredientes o los componentes y se registra la versión usada para reservar. Si la bodega de venta permite negativos, se reserva toda la cantidad aunque el saldo quede negativo. Con control de existencias, los faltantes conservan el pedido en revisión. Al editar se conserva la versión reservada y se aplican las diferencias de cantidades. Al cancelar se libera la reserva de acuerdo con el estado de preparación.

Al facturar desde Pedidos, el motor consume directamente la reserva de `PED`. Los pedidos anteriores que conservan sus componentes en la bodega de venta mantienen ese origen. La factura respeta la versión de composición con la que se reservó el pedido.

Para una venta de caja que proviene de un pedido recuperado, la recepción reconoce el recibo de emisión del borrador online o la preparación de la recuperación en la caja instalada. La versión del documento en la cola conserva ese origen para que los trabajos anteriores mantengan su comportamiento. El motor devuelve la reserva desde `PED` a la bodega guardada en el pedido y consume desde esa bodega la venta final, con las modificaciones hechas en caja. El retorno interno y el consumo se escriben en la misma secuencia y transacción, por medio del mismo constructor de traslados y el escritor de inventario. La publicación fiscal y la impresión conservan su flujo. Los movimientos del retorno comparten el documento de la venta y el costo de venta se calcula a partir de sus movimientos de consumo.

La anulación antes de la emisión devuelve de inmediato la reserva de los renglones que no se enviaron a preparación. Los renglones con comanda se incluyen en las solicitudes de cancelación de la bandeja de cocina. La estación confirma si se prepararon y el supervisor aprueba el movimiento con el mismo flujo de corrección de mesa. La reserva de la parte sin preparar vuelve a la bodega guardada en el pedido. Si hubo preparación, la pérdida irreversible usa `PED` para la existencia reservada y la bodega de origen para la existencia que seguía allí. El pedido se anula una vez y los reintentos conservan las resoluciones registradas.

**Publicar y tomar el pedido.** En Menú digital → Presentación, cada sede puede cargar o quitar su foto panorámica de portada. La cabecera muestra aparte el logo del perfil de la empresa, cuando existe. La portada usa el almacenamiento de imágenes de la sede y las fotos de los platos conservan su origen en el catálogo. En Menú digital → Pedidos, la sede habilita la recepción, las modalidades y los grupos de opciones sobre su selección publicada. Para habilitar pedidos se necesita el WhatsApp configurado, al menos una modalidad y una bodega de venta vigente en la ficha de la sede. El pedido conserva su bodega de origen cuando cambia la configuración. Pausar la recepción conserva la carta y permite atender pedidos ya registrados.

1. El visitante abre el enlace de la sede, elige productos, cantidades, adicionales e indicaciones por línea. Al tocar un plato se abre su foto, descripción y opciones. La misma ficha permite agregar el plato y editar los adicionales de una línea que ya está en el carrito. El servidor deriva sede y tenant del código publicado. Comprueba en conjunto productos, opciones permitidas, cardinalidad del grupo y modalidad, también si la configuración cambió con el carrito abierto. Una bebida incluida conserva la composición del combo, un extra cobrado tiene su propio producto y «sin cebolla» viaja como indicación de cocina. Dos unidades con indicaciones distintas deben seguir siendo distinguibles hasta la comanda.
2. La carta muestra el precio unitario de referencia de cada plato y adicional. Al abrir o ajustar el carrito se cotiza automáticamente el conjunto con Pricing. El carrito muestra el importe cotizado para cada plato y adicional junto con su cantidad, los datos de contacto y la confirmación. El total del carrito y de la confirmación se presenta redondeado a la unidad monetaria más cercana. La cotización y el pedido conservan sus importes exactos. Las escalas siguen la regla sobre la cantidad acumulada del producto. Al facturar se usan los valores pactados. Para domicilio se muestra el total de productos y el restaurante confirma el costo de entrega con el cliente.
3. Se guarda un único pedido en `dbo.Orders` y `dbo.OrderItems`, pendiente de aceptación. Recogida pide nombre y teléfono. Domicilio incluye la dirección de esa entrega. El campo `RestaurantOrderMode` conserva la modalidad y el registro anónimo mantiene nulo el par cliente/sede de cliente. Los adicionales se guardan como líneas comerciales que identifican su renglón principal. Su cantidad por plato se multiplica por la cantidad del plato antes de cotizar y guardar. Omitir la cantidad equivale a una unidad por plato. Los mínimos y máximos del grupo siguen aplicando sobre los tipos de adicionales elegidos. El servidor comprueba pertenencia, límites de selección y cantidad por conjunto.
4. **Registrar y abrir WhatsApp** guarda el pedido, muestra la confirmación y luego intenta abrir el chat de la sede. La confirmación incluye **Abrir WhatsApp de la sede** para los navegadores que requieren un toque adicional. El mensaje usa los datos del envío confirmado y el total devuelto por el servidor. La URL compartida contiene el número y los identificadores del detalle. Sirve metadatos de texto sin imágenes ni datos de contacto y no consulta el pedido. Al abrirla en el navegador, dirige al detalle autenticado existente, con un enlace manual disponible si el navegador no ejecuta JavaScript. El visitante pulsa Enviar en WhatsApp. Si cierra la app, bloquea la apertura o vuelve a tocar el botón, el restaurante ya tiene el pedido. La clave idempotente por sede conserva el resultado de una respuesta perdida y rechaza contenido distinto con la misma clave. Pausar la recepción después del registro tampoco invalida ese resultado.

**Atender, preparar y facturar.** El enlace abre el detalle con sesión y permiso de la sede. El encabezado muestra la modalidad y los datos de contacto registrados, incluida la dirección cuando aplica. Aceptar es una acción explícita. Con faltantes y negativos deshabilitados, el pedido queda **En revisión** y reserva las líneas que alcanzan. El personal puede volver a validar las cantidades pendientes o cancelar el pedido y devolver la reserva. El reintento de la versión anterior devuelve el estado autoritativo sin repetir efectos.

La lista de Pedidos abre con **Disponibles**, **Por aceptar**, **Requieren revisión**, **En preparación** y **Listo para entregar** seleccionados. El filtro de estado permite combinar opciones y aplica el conjunto al paginar. La lista permite aceptar desde el renglón y el detalle ofrece la misma acción. La aceptación exitosa reserva y crea las comandas en una sola transacción. Las rondas y líneas conservan el origen tipado por cuenta de mesa o por pedido y renglón de esa misma sede. Solo se envían productos con estación asignada. La configuración de cada estación determina pantalla, impresión y avisos. Las comandas identifican número de pedido, modalidad y observaciones. Pedidos muestra **En preparación** mientras haya alguna comanda pendiente o en preparación. Al marcar la última lista, muestra **Listo para entregar**. Un pedido sin preparación se muestra listo al aceptarse. Ambos estados operativos se calculan a partir de Comandas. El pedido aceptado conserva el estado comercial **Disponible** que leen la recuperación y la facturación existentes.

#### Diseño de liberación desde Pedidos

**En proceso** indica una recuperación con propietario vigente. En el detalle, **Liberar pedido** muestra el estado que se verá después de liberar y un campo de observación opcional. Identidad concede esta acción a Administrador y Administrativo con acceso de lectura a pedidos en la sede seleccionada. Los roles y sus asignaciones por sede conservan su flujo habitual. El despliegue conserva las asignaciones y los permisos almacenados. La auditoría conserva pedido, recuperación, usuario que libera, hora y observación.

Liberar deja el pedido de Mis rutas visible como **Disponible** cuando ese era su estado comercial. Un pedido de restaurante conserva el estado calculado por Comandas. El inventario reservado, el documento y las comandas siguen el flujo propio del pedido. Si la emisión ya fue aceptada, la operación de liberación se rechaza.

La caja comprueba la propiedad de su recuperación dentro de la operación que guarda o prepara la emisión. La decisión requiere el identificador de la recuperación y el borrador vigente en la misma sede, usuario y sesión. Una caja cuyo bloqueo fue liberado o reemplazado recibe un conflicto específico. La caja descarta solo ese borrador en el servidor y presenta «El pedido cambió o fue liberado. Vuelve a recuperarlo para continuar». Un fallo de red o una novedad de pago conserva el borrador. La recuperación y la liberación siguen la caducidad existente sin consultas periódicas desde el punto de venta. Si la vigencia venció y otra caja adquirió el pedido, la operación anterior se rechaza. Si nadie lo tomó, el servidor puede completar sobre la recuperación original siempre que no esté liberada, validando el propietario bajo bloqueo en la transacción.

Guardar o emitir un pedido recuperado desde una caja instalada necesita conexión para verificar su recuperación con el servidor. Si se pierde la conexión, el borrador conserva todos sus datos hasta que se pueda validar. Las ventas nuevas de una caja enrolada conservan su operación sin conexión. Si una caja instalada obtuvo autorización para preparar la emisión justo antes de desconectarse, se usa el estado de esa preparación para impedir que otra caja la emita o libere simultáneamente.

La caja instalada confirma un único identificador de documento con Pedidos antes de confirmar la transacción local. La confirmación y la liberación usan el mismo bloqueo de pedido y recuperación. La llamada tiene un presupuesto de cinco segundos y las ventas sin pedido recuperado siguen sin esa consulta. Ante una respuesta perdida, el borrador reintenta con el mismo documento. Al reiniciar una venta recuperada que había intentado emitir, la caja comprueba bajo el bloqueo local si ya existe el comprobante antes de liberar la preparación. Las recuperaciones de versiones anteriores quedan protegidas contra liberación remota hasta que salgan de caja. El canal existente avisa a la caja instalada y la interfaz lee el borrador activo después de que el servicio descarte el anterior.

Guardar un pedido público recuperado usa el escritor de pedidos y conserva el consecutivo, la dirección, el teléfono y los vínculos de las comandas. La reserva aplica solo la diferencia de cantidades y respeta la bodega original. Un renglón retirado que fue enviado a cocina queda conservado para auditoría y desaparece del detalle comercial, el cálculo de inventario y la facturación. Guardar no envía comandas adicionales. Si faltan existencias y la bodega exige saldo, se mantiene la reserva previa y la caja puede corregir las cantidades. Después de guardar pedidos que retiren renglones de comanda, cualquier reversión de aplicación debe conservar la lectura de renglones vigentes y la guarda de emisiones locales ya preparadas.

La sede en modo Restaurante y bar edita los pedidos desde Pedidos y factura con el flujo del listado. Venta directa y Tienda conservan Recuperar. El editor de pedidos públicos acepta cambios en pedidos por aceptar, en revisión y aceptados sin emisión ni recuperación activa. Al editar un pedido aceptado valida la versión y ajusta la diferencia de reserva en la bodega de origen. Si falta inventario en una bodega que prohíbe negativos, conserva el pedido y la reserva anterior. Los renglones enviados a cocina no se pueden reducir por debajo de la cantidad que registra su comanda. Editar mantiene el estado operativo de cocina y no genera nuevas comandas. Los contratos de recuperación existentes conservan compatibilidad con las cajas instaladas.

La prueba de concurrencia confronta dos cajas con el mismo pedido y verifica que liberar, guardar y facturar se excluyan correctamente. El reintento de un guardado o emisión que ya terminó devuelve el resultado registrado. El reintento de liberar identifica la recuperación original para proteger cualquier recuperación posterior. También se verifica que cerrar o limpiar el borrador anterior conserve la recuperación nueva y que los pedidos públicos recuperados puedan guardarse en el mismo consecutivo sin perder su contacto ni sus vínculos con cocina.

**Entrega y recaudo.** Despacho toma el nombre, la dirección y el teléfono del domicilio mediante el vínculo pedido–factura y los conserva al adjuntar la venta. La modalidad domicilio por sí sola no genera despacho, deuda o pago. La emisión sigue la política de sesión y forma de pago, incluida la validación de crédito e identificación cuando corresponda. El medio recibido y su conciliación pertenecen a Despacho. El mensaje de WhatsApp no acredita dinero recibido.

**Comprobaciones antes de habilitar una sede**

| Escenario | Resultado que se debe demostrar |
| --- | --- |
| Dos sedes con la misma carta y números distintos | Cada QR abre su sede. El mensaje se dirige al número configurado para ella. El enlace del personal conserva el pedido tras el login y exige acceso a esa sede. El código público no permite leer teléfono o dirección de otros compradores. |
| Pausa, cambio de precio o retirada de un adicional durante la captura | El servidor revalida la selección antes de crear. El visitante revisa los cambios. Un doble toque, respuesta perdida o reapertura de WhatsApp conserva un solo número y un solo pedido. |
| Dos operadores y stock insuficiente | La aceptación con versión y la reserva ocurren una vez. Un pedido en revisión puede volver a validar faltantes o cancelarse. Con negativos habilitados la reserva completa pasa a `PED`. Al facturar se consume la reserva. |
| Varias estaciones y productos sin preparación | Cada estación recibe solo sus productos. La última comanda lista cambia el pedido a **Listo para entregar**. Se puede facturar con comandas pendientes. |
| Combo con bebida incluida, adicional cobrado y platos con observaciones distintas | Se conserva el precio pactado y cada instrucción llega a su estación. Un reintento no repite comanda ni impresión. Se verifica la descarga de producto o receta y se impide facturar dos veces desde caja y lote. |
| Domicilio de invitado, dirección distinta de la habitual y recogida | El destino de entrega coincide con el solicitado. La recogida no exige dirección. El pedido pendiente no aparece como pagado y los movimientos de entrega/conciliación coinciden con la forma efectivamente utilizada. |
| Regresión y rendimiento | Cubrir carta QR de consulta, pedidos de bot/vendedor/POS, lote, caja instalada y mesas existentes. Medir primera página y siguiente con catálogo representativo, y comparar el número de consultas de un pedido de una línea frente al máximo admitido. Fijar límites de líneas, cantidades, texto y frecuencia del registro público antes de habilitarlo. Resolver precio y disponibilidad por conjunto, con una respuesta autoritativa por comando. |

El despliegue debe ampliar primero los contratos, restricciones SQL y lectores de origen/estado. Habilitar la recepción por sede solo después de comprobar detalle, aceptación, cocina y emisión. Para detener nuevas capturas se pausa la recepción y se conserva la atención de los pedidos registrados. Referencias de implementación: [Pedidos](orders-slice-design.md), [reglas de disponibilidad](../../src/Modules/Orders/Auraly.Domain.Orders/OrderRules.cs), [consulta de carta](../../src/Infrastructure/Auraly.Infrastructure.Persistence/SqlRestaurantDigitalMenuStore.cs), [estructura de comandas](../../database/Auraly.Database/Tables/RestaurantCommandCards.sql) y [origen de los documentos de despacho](../../src/Modules/Dispatching/Auraly.Infrastructure.Dispatching/SqlDispatchStore.cs).

## 11. Integridad, conexión y administración

Mutación: OperationId, hash, versión esperada y recurso; actor/scope derivados de autorización. Misma clave/contenido recupera recibo; otro contenido se rechaza. Apertura y emisión únicas por origen; cantidades controladas por incorporación/porción/intento físico. Reloj servidor y secuencia, no reloj del dispositivo.

Restaurante solo online contra servidor SaaS/on-premise accesible. Sin captura desconectada, draft local autoritativo ni pedidos acumulados para subir. Sin red: último confirmado en lectura/desactualizado, bloqueo de mutaciones/envío/cobro/reclamos de impresión. Resultado incierto se concilia por clave original. No fallback de mesa a caja local.

Configuración por propietario: Organization modo de punto de venta por sede, limpieza/comensales; Sales plano/mesas/estaciones/comandas; Catalog ingredientes/recetas/menú; Parties Mesero; Identity/Authorization acceso; Printing perfil físico; Accounting cuentas. Formularios enlazan sin duplicar campos. El selector de modo de §3 es la única configuración de entrada; no existe activación adicional.

Catálogos/opciones de negocio desde tabla/API, paginados si aplica; labels y presets editables persistidos. Estados técnicos tipados protegen transiciones. Motivos desde BusinessReasons. Sin semillas que sobrescriban personalización ni datos del desarrollador como defaults.

Observabilidad: latencia de captura/envío/recepción, conflictos, estación retrasada, impresión/reimpresión, cancelaciones pendientes, costo perdido, emisión incierta y efectos pendientes. Consultas paginadas e integración con Reporting; no otro consolidado ni jobs preventivos.

### Presupuesto y medición del camino crítico

Antes de programar cada etapa se fija un volumen representativo desde un negocio piloto y un tenant existente: mesas, líneas por cuenta, productos, ingredientes por receta, estaciones, comandas pendientes y clientes conectados. Apertura del plano, lectura autorizada de cuenta, agregar línea, enviar ronda, facturar, publicar carta y cancelar preparado tienen dueño único de carga/actualización. Medir primera página y siguientes de listas con filtro/orden/límite SQL antes de enriquecer; conteos agregados separados. La primera carga del plano, una cuenta y un catálogo usa consultas por conjunto acotadas por tenant/negocio; fotos e ingredientes no generan I/O por tarjeta o línea. Los comandos devuelven estado autoritativo reutilizable, push invalida una sola lectura acotada y no hay polling periódico ni refetch de vistas ocultas.

Ventas, devoluciones y operaciones de inventario conservan el umbral automatizado local vigente de **dos segundos** medido por StartedAt/CompletedAt del motor, sin carga de diagnóstico concurrente. La latencia de pantalla y número de viajes se presupuestan con una medición base del mismo entorno antes de cada etapa y se comprueban con el volumen piloto y el doble de líneas/mesas; el presupuesto aprobado se registra en el cambio que implemente esa etapa. Ninguna etapa se considera terminada si crecen linealmente consultas o viajes por ingrediente, producto, mesa, comanda o receptor. El receptor de impresión reclama por lote/destino y no pregunta a cada tablet.

## 12. Plan de implementación y despliegue

Las reglas funcionales y fronteras de este diseño están cerradas. Los nombres físicos de contratos/tablas se ajustan a convenciones; la medición base y el presupuesto cuantitativo de pantalla se fijan antes de programar cada etapa según §11.

| Etapa | Entrega vertical |
| --- | --- |
| 1. Identidad/configuración | Modo POS por sede y entrada autorizada, Mesero independiente, permisos/matriz de acceso, estaciones/comandas y perfil de impresión. |
| 2. Plano y mesas | Maestro/alta rápida de mesas, Estudio de salón, publicación/versiones, mapa/lista sin plano, cuenta única y acceso autorizado. |
| 3. Cuenta/factura/auditoría | Persistencia gastronómica, incorporaciones, intento independiente y emisor vigente con campos opcionales; limpieza segura. |
| 4. Preparación | Rondas/parciales/correcciones, push/cursor, audio e impresión por estación. |
| 5. Receta/pérdida | Elegibilidad, componentes/snapshots, consumo al facturar y cancelación antes/después, Damage sin AVE, devolución sin reposición y contabilidad. |
| 6. Menú público | Proyección segura, categorías/productos, marca, enlace/QR, precios vigentes y experiencia móvil. |
| 7. Experiencia integrada | Vista táctil/diálogos y recorridos completos en dispositivos; pruebas de compatibilidad y fallos. |

Operación real gastronómica requiere las siete etapas, auditoría y cancelaciones incluidas; cada negocio puede comenzar con inventario de producto terminado y activar la modalidad de ingredientes solo cuando cumpla §7. Elegir el modo de la sede permite acceder a su configuración aunque aún no tenga mesas o plano; cada operación exige sus prerrequisitos válidos en servidor, sin admitir pedidos/cobros con integridad incompleta. Migraciones aditivas schema-first, contratos opcionales y seeds idempotentes. El enrolamiento, preparación, borrador, recibos normales y formato histórico de facturas locales no cambian. El catálogo local añade la columna compatible `IsIngredient` para filtrar captura después de sincronizar; el enrolamiento nunca se condiciona a esa clasificación.

Orden de publicación segura: (1) ensayar la migración aditiva y verificar que todas las sedes actuales queden en Venta directa; (2) desplegar lectores, API y **todos** los procesadores/document handlers compatibles con payloads viejos y nuevos antes de publicar la selección de Restaurante y bar; (3) ejecutar regresiones de contrato/huella y venta normal con tenants anteriores, verificar que ningún ejecutor incompatible pueda reclamar trabajos; (4) comprobar en un negocio piloto el recorrido de seleccionar Restaurante y bar, configurar mesas/productos/estaciones y operar con inventario, contabilidad e impresión conciliados. El piloto valida la implementación, no es un flujo obligatorio de activación para cada tenant. Una vez publicada la función, basta guardar el modo de la sede mediante la configuración autorizada. No hay publicación a DEV desde checkout no integrado en origin/main ni despliegue a producción sin instrucción explícita del usuario.

Volver a Venta directa impide nuevas aperturas de mesa y deja terminar cuentas/trabajos con una versión compatible. Ese cambio de configuración es también la medida de contención del rollback operativo: conservar ejecutores capaces de procesar/consultar lo ya aceptado y conciliar pendientes; **no** revertir esquema o binarios si quedarían payloads o cuentas incompatibles. No se añade un interruptor de activación para rollback. La reversión de datos solo se planea tras comprobar que no existan referencias activas y nunca borra origen/eventos/trabajos/plantillas. Modificar datos del restaurante no borra historia de ventas normales. Trabajar en único checkout preservando cambios ajenos.

### Inicio de implementación: base de la etapa 1

El primer incremento prepara `Businesses.PointOfSaleMode` con `DirectSale` por defecto y `RestaurantBar` como segunda modalidad. La columna no admite nulos ni códigos ajenos a esas modalidades; el valor por defecto del esquema aditivo cubre todas las filas históricas. Los DTOs existentes de sedes admiten el campo opcional: omitirlo al crear usa Venta directa y omitirlo/null al editar conserva la modalidad guardada. `BusinessAdminService` mantiene la escritura y el scope actuales, valida selecciones nuevas con el catálogo persistido `point-of-sale-mode` y devuelve el estado guardado. El puerto existente `IReferenceOptionStore` pasa al proyecto de contratos de Catalog para reutilizar el mismo store y registro DI sin depender de su implementación de aplicación.

La plantilla de acceso `WAITER` se inicializa con `restaurant.attend` al aprovisionar un tenant que empieza como restaurante. `RestaurantWaiterRoleEnsure` recibe el identificador de ese tenant dentro de la transacción de alta. Los despliegues registran las opciones de modo y las definiciones de permisos. Crear, cambiar el modo o desactivar una sede existente conserva los roles, los permisos asignados y el acceso de sus usuarios. Un administrador autorizado gestiona esos accesos desde Identidad. La plantilla de acceso es independiente del rol comercial Mesero en Terceros.

El siguiente incremento implementa ese rol en el workspace existente de Terceros: reutiliza `Parties`, identificación, contactos y sedes, `CommercialPartyRoleService`/su store y el recibo de creación vigente. Añade únicamente la especialización `parties.Waiters` (una por tenant/Party); no es otro maestro de personas ni duplica sus datos. No hay tabla de asignación a sedes. La clave compuesta impide relacionarla con un tercero de otro tenant. La creación no produce Usuario, Empleado ni asignación de rol de acceso; tampoco vincula una cuenta por coincidencia de correo. El usuario se vincula manualmente por los comandos existentes. El recibo incorpora un hash nullable para conservar Seller/Carrier históricos; Waiter exige hash y rechaza reutilizar una operación con otros datos. El guardado de nombre corto usa la versión de Party y auditoría en la misma transacción, con rollback ante una versión obsoleta. El schema nuevo `parties` pertenece al módulo y no mueve las tablas históricas de `dbo`.

Terceros presenta Mesero en alta, filtros y navegación, con ficha compartida por tenant y estados de vínculo/acceso. El selector de tipos de rol obtiene labels, descripciones y orden del catálogo persistido `party-role`, con un solo propietario de carga. Los selectores de personas siguen usando `parties/role-options` paginado. La información de permiso de atención en el detalle es orientativa; no sustituye la autorización de una operación gastronómica. La recuperación local del formulario administrativo usa la infraestructura existente y no es un borrador operativo de restaurante ni permite enviar pedidos desconectados.

Presupuesto del maestro Mesero: páginas de hasta 100 terceros y opciones con filtro/orden/límite SQL antes de enriquecer; un comando de base de datos para conteo y página, sin consultas por tercero. La proyección de permiso usa el mismo comando de roles del detalle. La edición de un tercero con solo Mesero reutiliza la respuesta autoritativa sin otro GET de detalle; cuando hay comandos independientes de otros roles/sedes con respuestas parciales se conserva una lectura acotada después de todos los guardados. No hay polling ni suscripciones nuevas. Objetivo local para primera y siguiente página de 20 sobre 80 fichas: menos de dos segundos por página, medido sin otros builds/suites concurrentes; se requiere ampliar volumen en el piloto.

Presupuesto de esta base: **cero consultas adicionales en lectura individual/listado de sedes** y en edición con modo omitido o sin cambio; máximo **una lectura del catálogo** al crear/cambiar modalidad, independiente de cuántas sedes existan. No hay consulta posterior al guardado, suscripción nueva ni polling. Pruebas de servicio verifican cardinalidad con páginas de 20 y 100 sedes, aislamiento y compatibilidad de omisión; integración SQL verifica backfill aditivo, repetición del seed y autorización por API. Se mantienen además los presupuestos temporales ya automatizados de pedidos y facturación masiva.

Esta base **no es la etapa 1 completa ni una entrega gastronómica operativa**: el formulario de sede ya muestra el modo desde el catálogo persistido, pero `/pos` aún no enruta a restaurante y no existen mesas, borrador, estaciones ni comandas. El maestro Mesero ya tiene alta/configuración; las restricciones de desactivación con cuentas abiertas se completan con el ciclo gastronómico antes de publicar la operación. No se debe publicar como función usable ni cambiar sedes reales a RestaurantBar con esta versión parcial. No es un nuevo interruptor de activación: es la frontera de publicación de §12. Las siete etapas y la validación posterior en DEV siguen pendientes antes de declarar listo el restaurante.

**Verificación posterior del maestro compartido y del formulario de sede, 2026-10-08:** compilación del proyecto ServerSlice sin errores ni advertencias; 112/112 pruebas SQL seleccionadas de Mesero, Terceros, configuración, borrador online, pedidos, facturación y devoluciones; 205/205 pruebas de caja local. El administrador pasó TypeScript y build de producción; ESLint terminó sin errores y con nueve advertencias preexistentes. El recorrido Playwright del alta/edición de Mesero sin habilitación por sede pasó en el standalone compilado. `git diff --check` no detectó errores. Estas pruebas locales no validan las siete etapas, la navegación gastronómica ni DEV; sigue prohibido cambiar una sede real a Restaurante y bar o publicarlo como flujo operativo hasta cerrar §12 y A01–A46.

**Inicio de la etapa 2, 2026-10-09:** Sales añade maestros separados `sales.RestaurantRooms` y `sales.RestaurantTables`, ambos acotados por tenant/negocio y con identidad estable, código de mesa único por sede, versión de fila y auditoría en la transacción. El mismo API de Sales sirve a Configuración → Restaurante → Salones y mesas y servirá a la futura vista Mesas y al Estudio; aún no hay plano, estado de ocupación ni borrador gastronómico. Una mesa puede crearse sin salón ni dibujo; la pantalla administrativa funciona en luz, oscuro y móvil. Permiso vigente `businesses.update` configura, `restaurant.attend` puede leer, y el modo de venta directa no hace consultas a estos maestros. La API pagina en SQL antes de proyectar, con conteo y página en un comando. Una creación repetida con la misma identidad y datos devuelve la fila existente sin segunda auditoría; versiones obsoletas y códigos duplicados se rechazan. Build SQL y ServerSlice pasaron sin advertencias; 3/3 pruebas SQL específicas y 1/1 recorrido Playwright de crear salón/mesa y editar pasaron. El build de producción del administrador, TypeScript y ESLint de archivos nuevos pasaron. La suite comercial integral y la validación de DEV siguen pendientes después de conectar el flujo operativo.

**Avance posterior de la etapa 2, 2026-10-09:** existe una cuenta gastronómica nueva por mesa con exclusión de apertura simultánea, ocupación, incorporaciones individuales con autor/hora, cantidades pendientes corregibles, versión e identidad de operación para reintentos. La vista táctil lista las mesas creadas aunque no haya plano, abre la cuenta, muestra categorías e imágenes o iconos de respaldo, y permite añadir o reducir productos. `/pos` dirige la sede recordada de Restaurante y bar a esa vista, mientras la sede Venta directa conserva su pantalla. La selección gastronómica no abre el borrador normal; el cajero conserva la apertura de su WorkSession mediante el selector habitual. La sede abre únicamente la pantalla de su modo configurado; no hay cruce directo entre Venta directa y Mesas. La validación de este incremento fue local y parcial; las piezas posteriores se describen abajo. El restaurante todavía no debe habilitarse en DEV ni producción.

**Avance de configuración de atención, 2026-10-09:** la sede persiste `RestaurantRequireWaiterCredential` y `RestaurantRestrictTableToWaiter`, con formulario condicional y rechazo de exclusividad sin clave. La selección de mesero en puesto compartido ya comprueba clave principal o secundaria cuando la sede la exige y entrega una intervención ligada a mesa, sesión conectada y mesero; se libera al volver a Mesas o terminar la sesión. Sin exigencia de clave, la selección identifica al mesero sin pedir secreto. La política de exclusividad se aplica en el servidor. No existe un temporizador de intervención. Estas piezas aún no habilitan el POS gastronómico para operación ni publicación.

**Validación local de este avance:** SQL y API compilan sin advertencias; 18/18 pruebas SQL de cuenta/selección/borrador normal y 68/68 de checkout, temporales, recuperación y facturación de pedidos pasaron. Arquitectura: 69/69 tras actualizar el test del camino común de búsqueda y precios, manteniendo la exigencia de un solo comando SQL. Administrador: TypeScript, ESLint de los archivos modificados, build de producción y 246/246 pruebas del POS web aprobados. En navegador local, 2/2 recorridos simulados verificaron mapa sin plano, captura/corrección táctil, retorno automático a restaurante sin jornada para mesero, y jornada vigente del cajero; se inspeccionaron luz, oscuro y móvil. Estas pruebas **no son el ensayo integral contra API/SQL reales** que se hará al completar las siete etapas, ni sustituyen las pruebas en DEV y hardware.

**Avance de enrutamiento del 2026-10-09:** se agregaron estaciones por sede (preparación o retiro, tiempo objetivo, activación) y la asignación de destino por `BusinessId + ProductId`, reutilizando la ficha de producto del tenant. La API valida producto, sede y estación activos, exige permiso de configuración, usa versiones para impedir sobreescrituras y audita los cambios. La pantalla de configuración permite crear y editar estaciones, buscar un producto y asignar su destino en esta sede. En ese incremento aún faltaban la comanda y el envío de rondas; la etapa de comandas permanece abierta. Estos datos no se usan para cobrar ni descargar inventario.

**Validación local del enrutamiento:** la base y la API compilaron sin errores; 4/4 pruebas de integración del maestro gastronómico comprobaron permisos, alcance de sede, lectura de destino, versiones y bloqueo de desactivación con productos asignados. TypeScript, ESLint de los archivos nuevos, compilación de producción del administrador y el recorrido visual automatizado de creación de salón, mesa, estación y destino aprobaron. Se revisó la pantalla en luz y oscuro. Aún no es una validación real del envío de comandas ni de impresoras.

**Avance de captura y envío manual, 2026-10-09:** tocar un producto lo deja Pendiente; Enviar pendientes agrupa una ronda por estación y Enviar este producto alcanza solo una incorporación. El servidor bloquea el lote completo ante destino o comanda inactiva, conserva el destino en la tarjeta, incrementa la versión de cuenta y deja auditoría, recibo idempotente y aviso durable en el outbox existente. La cuenta muestra el destino vigente para pendientes y el destino congelado de enviados. El envío no toca inventario ni facturación normal. Una prueba de integración local cubre falta de ruta, envío, reintento sin duplicado, prohibición de editar lo enviado y rondas parciales sucesivas. **Aún faltan la lectura/transición de tarjetas por estación, la suscripción push de la tablet, la impresión física y el resto de etapas; no publicar este avance como restaurante funcional.**

**Avance posterior de comandas y rendimiento, 2026-10-09:** la vista de cocina/barra lee hasta 60 tarjetas por página con todas sus líneas en una consulta por conjunto, filtrada por tenant, sede y estación; dos índices cubren el orden general y por estación. Las transiciones comprueban versión y estado dentro de la misma escritura, con auditoría y aviso de sincronización. La tablet recibe avisos push e invalida la página visible, sin sondeo HTTP periódico. Al volver a primer plano o recuperar red reconecta y vuelve a leer las tarjetas; tras una caída prolongada puede programar otro intento de conexión sin consultar comandas por temporizador. El sonido se habilita mediante un toque explícito que desbloquea el audio del navegador y luego se reproduce al detectar una tarjeta nueva. La impresión física y la validación completa de facturación/DEV siguen pendientes; esta actualización no autoriza publicar el módulo como operación completa.

**Avance de observaciones y usabilidad, 2026-10-09:** cada incorporación pendiente admite una observación propia, versionada y auditada; la ronda congela ese texto en su línea de comanda y la vista de preparación lo muestra bajo el producto. Dos unidades iguales con indicaciones distintas mantienen líneas separadas. El servidor rechaza modificar una observación ya enviada, hasta que exista el flujo de corrección de comanda. La vista de comandas filtra por mesa mediante un selector buscable, distingue visualmente estaciones y estados, y solo ocupa el botón de la tarjeta que cambia. La navegación «Volver» conserva si la vista se abrió desde POS o desde el menú. El POS web toma la sede elegida arriba y deja seleccionar únicamente su bodega; el acceso de caja local conserva su sede enrolada. La impresora automática por estación todavía no está conectada.

**Evidencia del primer incremento (modo/plantilla), 2026-10-08:** checkout de trabajo sobre `main`, sin commit ni despliegue; SQL Server `.\LOCAL`, bases aisladas del fixture. `dotnet build Auraly.Commerce.sln --no-restore` y build Release de `database/Auraly.Database/Auraly.Database.sqlproj`: cero errores/advertencias. `BusinessPointOfSaleModeTests`: 11/11. Suite SQL seleccionada: 99/101 inicialmente; los dos fallos eran preparación de identidad ajena y conteo del nuevo rol en pruebas, corregidos y reejecutados con 8/8. Después del ajuste transaccional pasó otra ejecución 8/8; sobre la definición SQL final del rol pasaron nuevamente los dos casos afectados. Los escenarios comerciales aprobados incluyen `OnlineSalesDraftCommandTests`, `OnlineSalesDraftApiTests`, `OnlineSalesCheckoutTests`, `OnlineSalesTemporaryTests`, `OrderRecoveryTests`, `OrderBatchInvoiceTests`, `SourceOrderPosUploadTests` y `SalesReturnProcessingTests`, además del aprovisionamiento. La prueba de pedidos registró 231 ms en su medición de guardado y la de facturación masiva 598 ms por factura en un lote de dos, dentro de sus umbrales locales; no son benchmarks de restaurante.

`npm --prefix admin run test:pos`: 16 pruebas previas y 246 de la suite, todas aprobadas. `dotnet test tests/Auraly.Pos.Edge.Host.Tests/Auraly.Pos.Edge.Host.Tests.csproj --no-build --no-restore`: 205/205. Pruebas Foundation de arquitectura, migraciones, catálogo y mapeo/importación de pedidos: 110/111 inicialmente; la regla de transacciones detectó el procedimiento nuevo, se corrigió para que participe en la transacción del llamador y su repetición pasó 1/1. No se debilitó la regla. Los registros locales se guardaron en los directorios `TestResults` de los proyectos y `tmp/restaurant-pos-tests.log`; son evidencia de trabajo, no archivos productivos versionados.

Auditoría posterior del primer incremento: misma escritura de sedes y store de catálogo/DI, un inicializador de plantilla compartido por migración y aprovisionamiento, sin motor/cola/borrador alternativo para venta normal. Se revisaron autorización, scope por tenant, omisión/null compatible, transacción del llamador, bloqueos de creación de rol y reejecución sin restaurar permisos eliminados. No se asigna Mesero a usuarios ni se cambia login/WorkSessions. La consulta de catálogo es única por cambio y las lecturas paginadas no incorporan consultas por sede; no hay I/O por producto ni cambios de carga/suscripción frontend. No se modificaron rutas de Sales/Orders, contratos de caja local ni tablas de borrador/factura. `git diff --check` pasó. La prueba de backfill simula el esquema anterior dentro de una transacción revertida en SQL aislado: **no** sustituye el ensayo de actualización sobre una copia representativa de producción. Recorridos visuales integrados, dispositivos físicos y toda validación de DEV siguen pendientes; no hay una garantía de ausencia de regresiones para las etapas aún no implementadas.

## 13. Criterios de aceptación

### Compuerta de regresión comercial

A45 es obligatoria en cada entrega que toque la operación y antes de promover la función. Primero se ejecutan las suites locales contra SQL aislado y caja local; después de publicar un commit integrado en `origin/main` a DEV se ejecutan los recorridos de interfaz contra ese despliegue. El registro de evidencia distingue entorno, commit, comandos, resultados y pendientes. Pruebas locales o una maqueta no equivalen a DEV validado. Un fallo de guardar/recuperar/modificar/pausar/facturar o de emisión masiva impide declarar la entrega lista; se corrige y se repite el camino afectado. La publicación a producción sigue requiriendo la autorización explícita establecida en §12.

| ID | Escenario | Resultado obligatorio |
| --- | --- | --- |
| A01 | Caja local/normal | Mismo enrolamiento/preparación/draft/envío y resultado sin nuevos campos; omitidos/nulos compatibles, JSON/hash históricos idénticos y reintentos anteriores reconocidos; probar con sedes en ambos modos POS. |
| A02 | Mesero sin Usuario | Rol guardable sin alta/vínculo automático ni login; vinculación posterior manual sobre misma Party. |
| A03 | Matriz de acceso | Configuración por sede: compartido con clave exige selección y valida principal o secundaria; sin clave, selección desde puesto autenticado basta y audita usuario conectado + mesero declarado. Restricción por responsable obliga clave y otro mesero requiere supervisor. Tablet personal reutiliza sesión vigente. Clave inválida/cancelada o mesero sin vínculo/permiso no revela borrador ni abre mesa. Salir/vencer termina intervención compartida, sin cambiar login/WorkSession del cajero. |
| A04 | Concurrencia | Una cuenta/factura por origen; conflictos sin pérdida ni doble efecto. |
| A05 | Emisión y limpieza interrumpidas | Resultado original recuperable, atribución/auditoría intactas, nuevo ciclo con otra identidad. |
| A06 | Precuenta vieja | Mostrar consumo actual; no cobrar versión obsoleta. |
| A07 | Offline/reconexión | Cero nuevas mutaciones desconectadas; cursor/recibo sin duplicados; no polling. |
| A08 | Rondas/estaciones | Agregar cinco productos no emite ninguna comanda. Enviar pendientes crea una ronda atómica con tarjetas agrupadas por estación configurada, sin selector de destino; Enviar este producto envía solo la línea pendiente. Un incremento posterior queda pendiente, sin reenviar lo anterior. Sin ruta válida se bloquea el lote completo. Doble toque, respuesta incierta, conflicto de versión y reintento no duplican tarjetas/impresiones. Parcial 2/3 y correcciones coherentes. |
| A09 | Virtual/física/ambas | Una identidad, contenido consistente, acuses separados, múltiples tablets sin copias accidentales. |
| A10 | Impresora/fallo | Pruebas físicas 58/80 mm, recepción sin cajero de cocina, incertidumbre y copia explícitas, sin doble stock/pago. |
| A11 | Sonido/animación | Nueva llegada una vez; bloqueo/mute visibles, ráfagas/reconexión y movimiento reducido. |
| A12 | Editor completo | Plantilla/vacío/fondo, mesas personalizadas, paredes, arrastre/tiradores/giro, selección múltiple, deshacer y campos; crear mesa desde el editor reutiliza el maestro de Sales. |
| A13 | Publicación/plano | Detallado/simplificado fieles y lista equivalente; validación, versión y ocupado protegido al publicar/revertir; quitar del dibujo no elimina la mesa. |
| A14 | Ingredientes/receta | Selector solo ingredientes; exclusión online incluso por ID, unidades/versiones y dependencias válidas. |
| A15 | Inventario excluyente | Factura descuenta terminado o componentes, nunca ambos; comanda no genera kardex. |
| A16 | Cancelación antes de factura | No preparado: cero stock. Preparado: baja/gasto únicos al costo y sin retorno a AVE/disponible. |
| A17 | Cancelación después | Corrección sin reposición; reclasificación sin doble costo/stock; reembolso único. |
| A18 | Parcial/rehacer | Consumo real por intento y una unidad cobrable; sin pérdida duplicada. |
| A19 | Falla de motor | Rollback íntegro, retry del mismo job, sin avance o efectos parciales. |
| A20 | Auditoría | Agregar/quitar/enviar/cancelar/autorizar/cobrar visibles desde factura y origen sin factura. |
| A21 | Scope/permisos | IDs ajenos, revocación, replay y manipulación rechazados por API y receptor. |
| A22 | Usuario y sesión vigentes | Ana hace login; Luis y Marta se seleccionan y, si la sede lo exige, usan clave principal o secundaria para tomar pedidos sin cambiar el usuario conectado ni la WorkSession de Ana. Ana factura por el flujo actual y los detalles conservan qué mesero agregó cada producto. Si Ana también es Mesero, la titularidad y las reglas de sesión son idénticas. |
| A23 | Hardware/accesibilidad/tema | 1280×800, 1024×768, tablet vertical y 320–430 px; teclado/foco/lector y dos monitores sin fuga de sesión. Luz/oscuro en plano, cuenta, catálogo, editor, comandas y diálogos; contraste WCAG AA, estados reconocibles y cambio de tema sin perder contexto. |
| A24 | Migración/rollback | Contrato previo legible, filas históricas conservadas y reversión compatible con cuentas abiertas. |
| A25 | QR público por tenant/sede | Escaneo real abre carta correcta sin login, sin cruces de precios/tenant ni tokens; mismo QR tras actualizar. |
| A26 | Menú por categorías | Solo categoría/productos; foto/descripción/precio; exclusión de ingredientes, búsqueda y ficha sin carrito. |
| A27 | Publicación del menú | Preview/activar/desactivar, precio canónico publicado, datos privados ausentes, caché invalidada y offline identificado. |
| A28 | Menú accesible | Carta fotográfica/compacta de 320 px a escritorio, imágenes sin saltos, categorías legibles y movimiento reducido. |
| A29 | Composición y toque de línea | Mesas al 100%: plano publicado o lista de mesas por defecto, sin catálogo/cuenta. Tras acceso, cuenta izquierda ≈30% y productos/categorías derecha ≈70%; volver recupera Mesas. Mosaico agrega, +/− ajustan y tocar fila no abre editor; controles legibles en tamaños menores. |
| A30 | Aislamiento por modo | Dos tenants, uno existente en Venta directa y otro piloto con dos sedes de modos distintos: cero nuevas consultas o efectos gastronómicos durante Venta directa y ninguna asignación automática de Mesero a usuarios existentes; solo la sede Restaurante y bar acepta cuentas nuevas. Volver a Venta directa conserva pendientes y efectos aceptados, sin cambiar otra sede. |
| A31 | Producto y canales | Producto en modalidad **Ingredientes de la receta** no se vende por POS normal, pedido u otro canal sin soporte ni por ID directo; la modalidad Producto terminado conserva los canales actuales. El enrolamiento local siempre sigue disponible. Bootstrap y delta descargan `IsIngredient` sin cambiar `IsActive`; la versión local compatible filtra búsquedas, lector y adición y se prueba también la ventana desconectada con catálogo anterior. No hay ventas sin stock por desactivar ManageStock del terminado. |
| A32 | Maestros compartidos | Mesero/ingrediente/receta por tenant; misma ficha Mesero en todas las sedes sin otra habilitación. Estación por negocio y precio de ProductPrices de esa sede; editar Mesero actualiza su ficha compartida y no enruta pedidos de otra sede. |
| A33 | Costo y devoluciones | Costo real de componentes coincide entre kardex, detalle, contabilidad y Reporting aun si difiere del costo provisional; hash aceptado no cambia. `NotReturned` gastronómico reclasifica una vez el costo original sin stock, mientras las devoluciones normales siguen admitiendo solo `Sellable`. |
| A34 | Publicación y rollback | Schema aditivo probado con datos reales; ejecutores viejos fuera antes de publicar el modo Restaurante y bar; ventas normales y reintentos históricos conservan JSON/hash. Volver a Venta directa no abandona cuentas/trabajos ni obliga a revertir esquema. |
| A35 | Carga y consultas | Con volumen piloto y duplicado, presupuesto registrado y medido de primera/siguientes páginas y etapas críticas; consultas/viajes acotados al crecer mesas, líneas y componentes, sin N+1 de Damage, refetch redundante ni polling. Umbral local existente de dos segundos en motor conservado. |
| A36 | Mesa sin plano | Crear una y un lote de mesas desde configuración; sin plano publicado, aparecen de inmediato en Mesas como tarjetas/lista con estado y permiten abrir cuenta, enviar comanda y cobrar. Sin ninguna mesa, se muestra vacío con acción autorizada, jamás mesas inventadas. |
| A37 | Mesa y dibujo | Crear desde Estudio y desde el maestro produce la misma identidad. Un plano en borrador no altera operación; una mesa activa sin ubicación publicada permanece en Sin ubicar. Mover o quitar del dibujo no borra mesa, factura ni historial. |
| A38 | Alta de mesero | Tercero marcado Mesero sin usuario no inicia sesión; vinculación posterior manual y permisos vigentes llevan a Listo para atender. Misma ficha al cambiar sede, sin asignación comercial adicional. Ausencia de mesero con usuario autorizado muestra acción de configuración al administrador y no abre mesa anónima. |
| A39 | Fin de venta y nueva atención | Factura confirmada vuelve a Mesas en el salón/filtro anterior, muestra Ocupada/Pagada y conserva la cuenta/documento; emisión incierta no se declara cobrada. Con entregas resueltas, Cliente salió y Mesa lista liberan la mesa según configuración. Solo entonces se inicia el siguiente ciclo, con borrador distinto y facturas históricas intactas. |
| A40 | Migración y entrada según sede | Todas las sedes de todos los tenants existentes quedan explícitamente en Venta directa. Sedes nuevas también por defecto. Guardar Restaurante y bar basta para abrir Mesas, sin activación adicional. Reejecutar migración/seed no sobrescribe una elección posterior; omisión en actualización conserva el valor. Dos sedes de modos distintos abren sus pantallas; la caja local mantiene su arranque anterior. |
| A41 | Acceso de atención | Mesero con atención y sin `sales.create` entra a Mesas, agrega ítems, envía comandas y genera precuenta; no abre draft normal ni jornada financiera. Facturar/pagos/caja/Venta directa no aparecen y se rechazan también por API. Cajero navega a Venta directa con su contexto vigente, sin convertir cuentas ni saltar elegibilidad de recetas; no se montan ambas vistas ni duplican lecturas. |
| A42 | Cambio de modo | Administración autorizada guarda Venta directa o Restaurante y bar sin otro flag, entitlement ni paso de activación. Volver a Venta directa impide nuevas cuentas de mesa y conserva acceso autorizado a pendientes e historial; otra sede no cambia. Pantallas abiertas reciben el cambio sin perder capturas y el servidor revalida las operaciones. |
| A43 | Roles Mesero/Cajero | Mesero es un rol de acceso independiente de atención, sin permisos financieros. Probar usuarios con Mesero solo, Cajero solo y ambos: la combinación explícita permite atender y facturar con el login actual. Alta en Terceros no crea Usuario ni asigna roles. La identificación secundaria de atención no utiliza permisos de Cajero. La factura conserva usuario/jornada del cajero y autoría de los ítems; migraciones preservan permisos y personalizaciones existentes. |
| A44 | Sin cambios a login/WorkSessions | Clave secundaria no inicia sesión de sistema, reasigna WorkSession ni concede facturación delegada. Login, apertura/retoma, autorización de caja, SoldByUserId y cierre mantienen las reglas actuales. Se prueba con usuario Cajero, Mesero y ambos, y con pantalla compartida y tablet personal. |
| A45 | Regresión comercial obligatoria | En SQL local y después en DEV publicado: facturar venta directa; guardar pedido desde venta; recuperar pedido; modificar cantidades/productos y volver a guardarlo; recuperarlo y facturarlo; pausar/reanudar venta; facturar varios pedidos de forma masiva. Verificar documentos, totales, reservas/stock, sesión y reintentos sin efectos duplicados. Repetir transporte de caja local y online. Ninguna etapa ni publicación se valida solo con build. |
| A46 | Imágenes y acceso a comandas | Productos sin foto o con imagen fallida muestran icono estable en claro/oscuro; comandos accesibles por toque sin hover. Menú principal y POS abren la misma vista autorizada de Comandas, sin montar el POS ni duplicar suscripción/carga de estación. |
| A47 | Producción mínima | Producir una cantidad de terminado con stock y receta publicada descarga ingredientes y recibe terminado en un solo documento del motor existente, con costo trazable y autoría. Reintento no duplica movimientos; error no deja solo uno de los dos lados. Una venta posterior descarga solo el terminado. Producto sin stock y con receta descarga ingredientes solo al facturar; sin receta no mueve inventario. La venta directa, los pedidos y la caja local conservan sus efectos anteriores. |
| A48 | Puesto compartido y pendientes | Ana mantiene su login/jornada; Luis selecciona Mesa 4, se identifica, agrega cerveza y hamburguesa, envía solo cerveza y sigue; añade otra cerveza y usa Enviar pendientes, que dirige hamburguesa a Cocina y cerveza nueva a Barra. La primera cerveza no se repite. Al volver a Mesas se oculta la cuenta y Marta debe identificarse para intervenir. Guardar y volver conserva pendientes con indicador en Mesa 4; la precuenta imprime el consumo registrado y la factura bloquea esos pendientes hasta enviarlos o quitarlos. Probar también la restricción por responsable, sin restricción, tablets personales, luz/oscuro, pérdida de red y toques rápidos. |

Implementación: build/backend/SQL y pruebas frontend pertinentes; ampliar OnlineSalesDraftCommandTests, OnlineSalesCheckoutTests, OrderRecoveryTests, OrderBatchInvoiceTests, PosArchitectureTests y recorridos POS para probar que lo normal no cambia. Casos gastronómicos nuevos prueban contratos públicos, concurrencia, reintentos, efectos, dos tenants con sedes mixtas y cardinalidad de consultas. Ejecutar también devoluciones y caja local anteriores sin restaurante. Cada etapa termina con auditoría posterior contra AGENTS y documentos propietarios. Maqueta no certifica SQL, hardware o finanzas.

## 14. Referencias visuales y entrega de diseño

Investigación inicial de interfaces del 2026-09-09: [Toast](https://doc.toasttab.com/doc/platformguide/adminUiOptionsReference.html) y [enrutamiento](https://doc.toasttab.com/doc/platformguide/platformKitchenRoutingOverview.html), [Lightspeed Register](https://k-series-support.lightspeedhq.com/hc/en-us/articles/360050328394-Understanding-the-Register-screen), [Square plano](https://squareup.com/help/us/en/article/6427-building-your-floor-plan) y [menú](https://squareup.com/help/us/en/article/7804-organize-your-menu-with-square-for-restaurants), [Odoo restaurante](https://www.odoo.com/documentation/19.0/es_419/applications/sales/point_of_sale/restaurant.html) y [Fudo](https://fu.do/es/funcionalidades/). Se revisaron guías/capturas oficiales, no instalaciones comerciales ni tiempos medidos. Inspiración: zonas estables, selección directa, plano fiel, rondas y separación envío/cobro; funciones observadas como dividir cuentas no se incorporan por defecto.

Reanálisis funcional del 2026-10-08, con documentación oficial: [Square](https://squareup.com/help/us/en/article/6427-building-your-floor-plan) separa la creación de secciones/mesas de moverlas y cambiarles forma en el plano; quitar una del dibujo no borra sus datos. [Odoo 19](https://www.odoo.com/documentation/19.0/es_419/applications/sales/point_of_sale/restaurant.html) muestra Mesas, Caja y Órdenes como accesos y permite crear mesas desde configuración o el editor; también ofrece selector por número. [Lightspeed K](https://k-series-support.lightspeedhq.com/hc/en-us/articles/360050328394-Understanding-the-Register-screen) mantiene resumen del pedido y menú visibles en Register, mientras [su lista de órdenes](https://k-series-support.lightspeedhq.com/hc/en-us/articles/360050328594-Understanding-the-Order-management-screen) da búsqueda y estados, y [su configuración](https://k-series-support.lightspeedhq.com/hc/en-us/articles/1260804606610-Managing-and-understanding-POS-configurations) contempla crear mesas durante el servicio. [Toast](https://doc.toasttab.com/doc/platformguide/adminUiOptionsReference.html) distingue enviar a cocina, seguir en el pedido y guardar sin enviar. De estas referencias se adopta en Auraly maestro de mesa operable antes del plano, Lista/Plano, búsqueda rápida, resumen y catálogo simultáneos, y separación explícita entre captura, envío y cobro. La experiencia comparable no obliga a agregar a V1 división en varias facturas, reservas o venta directa sin mesa dentro de esta pantalla; sus límites de §1 deben mostrarse al evaluar el piloto según el tipo de restaurante.

Revisión del puesto compartido y las rondas, 2026-10-09: [Square toma de pedidos en mesa](https://squareup.com/help/gb/en/article/8152-take-orders-tableside-with-square-for-restaurants-mobile-pos) describe seleccionar mesa, agregar bebidas y pulsar **Send** para barra, y posteriormente agregar platos y enviarlos a cocina. [Toast, opciones de pantalla](https://doc.toasttab.com/doc/platformguide/adminUiOptionsReference.html) distingue **Send** (enviar y pasar al siguiente pedido), **Stay** (enviar y continuar el mismo) y **Hold** (guardar sin enviar). Se adopta esa separación de captura/envío/permanencia, con un flujo de identificación rápido para el computador compartido; los nombres y garantías transaccionales concretos son decisiones de Auraly en §3, §5 y §8, no afirmaciones sobre los otros productos.

La imagen aportada orienta fotos y selección táctil; la distribución final es la de §3: Mesas ocupa el área completa (plano publicado o lista predeterminada) y, tras acceso, cuenta/productos quedan en proporción aproximada 30/70. La maqueta de artifacts/restaurant-pos/auraly-restaurante.html usa datos ficticios y refleja el caso con plano; no demuestra todavía la variante sin plano ni autentica/factura/contabiliza/sincroniza/imprime realmente. Este documento define el contrato completo; las herramientas no simuladas exhaustivamente no se consideran implementadas.

Auditoría de diseño de septiembre: se retiraron visita paralela, ServiceOpen, alteración de draft/checkout normal, usuario automático por Mesero, huella, offline gastronómico y exclusividad incondicional por mesa. Se fijaron endpoint nullable mínimo, receta excluyente, consumo al facturar, pérdidas sin reposición, comanda sin job de inventario, impresora configurada en Comanda y editor personalizable. Esta nota histórica no sustituye los criterios de seguridad productiva agregados en octubre.

Verificación de la demostración (2026-09-10): recorrido automatizado del plano completo sin catálogo, apertura 30/70, clave obligatoria en puesto compartido aun sin exclusividad, rechazo/cancelación de acceso sin mostrar detalle, regreso al plano y nueva identificación, toque de línea inerte y aprobación supervisora. Se comprobaron cambio luz/oscuro conservando cuenta, cabecera blanca en luz, vínculo manual Mesero/Usuario, receta, edición/deshacer/preview/publicación del plano, configuración de impresora de comanda, menú/ficha pública, adaptación entre 320 y 1024 px, estado desconectado y movimiento reducido, sin errores JavaScript en ese recorrido. Revisión visual de plano y cuenta en luz, cuenta y editor oscuros y carta. `git diff --check` pasó para los documentos de aquella entrega. La revisión posterior conservó Sales/Authorization y el tema global como propietarios, sin cambios productivos ni nuevas fuentes de datos. Estas verificaciones históricas no equivalen a ejecutar los criterios actuales sobre producción: autenticación real, concurrencia SQL, contabilidad, push, impresión y dos monitores se validarán al implementar sus etapas.

Revisión crítica del 2026-10-08: fuente inspeccionada en contratos de venta, procesadores de venta/devolución/daño, writer de inventario, contabilidad y reporting, esquema y decisión de maestros del tenant. Hallazgos corregidos en este diseño: venta sin componentes desde un canal anterior, ejecutor antiguo con receta nueva, rol/ruta confundidos entre tenant y negocio, costo provisional usado como definitivo, disposición duplicada en devolución, cambio global implícito del modo POS y N+1 de Damage. Los nuevos A30–A35 son compuertas, no pruebas ya superadas. Esta revisión modifica solo el documento de diseño y la nota de vigencia del maestro de personas; no demuestra compatibilidad de una implementación futura ni habilita un despliegue.

Revisión funcional del 2026-10-08: la operación sin plano publicado, el maestro independiente de mesas, la creación autorizada durante el servicio, el alta guiada de Mesero y el retorno a Mesas tras facturar quedan definidos en §3–§6 y A36–A39. El plano es una representación opcional, no la condición para usar las mesas creadas. Estas son decisiones de diseño documentadas; no describen funciones ya implementadas.

Cierre de entrada al POS: §3–§6 y A40–A44 fijan modo por sede, nombres de las opciones, resolución automática al entrar y separación de atención Mesero/facturación Cajero. Queda retirada la propuesta de igualar sus permisos. El usuario conectado y su sesión de trabajo siguen funcionando como hoy; la credencial secundaria identifica al mesero que toma pedidos. Se inspeccionaron formulario/DTOs de sede, navegación, contexto/bootstrap online, `/pos`, aprovisionamiento de Cajero en `SqlTenantProvisioningStore`, validación de identidad de `ReceivePosSaleService` y sesión activa en `WorkSessionService`. Esta revisión documenta la extensión gastronómica, sin rediseñar login ni WorkSessions y sin declararla implementada.

### Presentación de cobros recibidos (2026-11-05)

Los productos ya cubiertos aparecen en el detalle inicialmente colapsado de cada
cobro recibido, debajo de sus medios e importe. Se usan las asignaciones guardadas
y las incorporaciones ya cargadas; no se consultan por producto ni se atribuye
ficticiamente cada artículo a un medio cuando el cobro fue mixto. Anular conserva
su comando y alcance de cobro completo. La selección principal muestra únicamente
cantidades pendientes. El pago en captura tiene un solo indicador: falta, exceso
electrónico, pago exacto o cambio en efectivo.

Al preparar la emisión, la UI conserva el orden de cobros guardado si hay cero o
un efectivo. Cuando existen varios, consolida por identidad de forma de pago,
conservando auxiliar/evidencia, importe, efectivo entregado y ajuste acumulado.
Dos cajas distintas no se fusionan. Conserva el orden relativo y los datos de los
otros medios (incluidas aprobaciones diferentes del mismo datáfono en cobros
parciales) y excluye la propina del consumo. UI y checkout verifican la misma
proyección por campos; la identidad no se descarta al emitir.

El selector conserva los tipos técnicos y muestra debajo las formas habilitadas
para ventas del catálogo del tenant. Con una forma elegible se usa esa identidad;
con varias se elige explícitamente. La cuenta bancaria proviene de la forma,
sin una segunda selección independiente. La captura valida en lote el catálogo
en la misma transacción y su recibo idempotente devuelve antes de esa validación.
La entrega de propinas consulta ese catálogo paginado con el uso `TipPayments`;
no crea otra salida de dinero ni cambia el cálculo del reparto. El processor
existente resuelve el auxiliar vigente al contabilizar ingreso o entrega, guarda
su evidencia aplicada y revierte una propina contra sus partidas originales.
La pantalla reutiliza el resultado de entrega para retirar los pendientes
seleccionados y agregar el historial, sin dos GET posteriores; la carga de la
siguiente ventana de pendientes se inicia mediante Actualizar pendientes.

La comparación interna de medios al emitir usa igualdad de campos de
`OnlineSalesPayment` en su orden canónico. Los decimales se comparan por valor:
`31400` y `31400.00` representan el mismo importe. No se usa igualdad textual del
JSON para dinero; continúan verificándose medio, importe, referencia, franquicia,
aprobación, cuenta, notas, efectivo entregado y ajuste. Esta corrección puntual no
cambia el contrato, los recibos idempotentes ni los efectos de facturación.

La entrada en línea de la aplicación instalada respeta la sede seleccionada, igual que el navegador. Una sede Tiendas o Restaurante usa el servidor y puede utilizar las impresoras locales sin preparar una caja SQLite; no cambia la identidad, el borrador ni la cola de la caja de venta directa ya enrolada.

En Tiendas, la captura comparte el borrador de Venta directa. Recuperar una venta
pausada restaura también el cliente y su sede desde el identificador del borrador;
la UI no presenta Consumidor final mientras exista un cliente pendiente de cargar.
La lista de líneas conserva espacio para dos tarjetas completas. Cuando ese mínimo
cabe, el cobro queda al fondo de su columna y las líneas desplazan su contenido;
en ventanas menores la columna crece y el cobro continúa debajo. Los accesos de
En espera y Pedidos abren un único panel lateral: sus listas no quedan montadas
ocultas ni crean otra consulta para contadores.

Una venta completada limpia el texto de búsqueda y vuelve a la primera página
del catálogo de Tiendas. Cancelar o rechazar el cobro conserva la búsqueda. El
catálogo recibe el ID del documento ya confirmado y actualiza su propio estado;
no se remonta ni vuelve a cargar las categorías. Mientras aplica esa limpieza,
no consulta productos con la búsqueda anterior y el cliente de la venta nueva.

La regresión de navegador cubre cancelación y confirmación del cobro, recuperación
del cliente con una sola lectura y diez tamaños entre 320×568 y 1920×1080.
La columna de la cuenta usa una pista de grilla que puede encogerse y no impone
su ancho mínimo de contenido sobre la pantalla de 320 píxeles. Los controles
conservan su tamaño táctil y el desplazamiento vertical de la cuenta.
Los botones de cobro y reintento permiten envolver su texto en pantallas
estrechas; se verifica el contenido del botón, además del ancho de la ventana.
`pos-composition-inventory-real.spec.ts` vende desde cada una de las tres pantallas
tres unidades de receta y de combo, con y sin inventario propio, y concilia los
saldos antes y después en la bodega seleccionada. Las facturas se confirman desde
la UI; las consultas de inventario sólo observan el resultado del motor canónico.
