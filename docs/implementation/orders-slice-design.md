# Rebanada de pedidos de Auraly Commerce

## Decisión central

La fuente canónica es el pedido que ya crea el bot en `dbo.Orders` y `dbo.OrderItems`. No se creó un segundo maestro de pedidos. El dashboard y el POS web consultan la API con JWT; el POS instalado enrolado usa `PosEdgeClient` y endpoints locales que reenvían cada operación al mismo caso de uso de Commerce con la identidad del dispositivo y del usuario local. Edge no posee estado comercial alterno del pedido.

Un pedido es comercial y no tributario. Guarda producto, cantidad, **precio público pactado incluido IVA**, descuento público y total comercial bruto. No congela el perfil ni la tarifa tributaria, la base gravable, CUFE, resolución o numeración fiscal. Al convertirlo en factura se consulta la configuración vigente del producto, se descompone el total público en base e impuesto y se construye entonces el snapshot fiscal inmutable.

`OrderItems.UnitPrice`, `OrderItems.DiscountAmount`, `OrderItems.LineTotal` y `Orders.Total` usan siempre esa semántica pública/bruta, sin importar si el productor fue bot, captura de vendedor o POS. Todo productor aplica una sola vez `MonetaryRounding.CeilingLineUnitPrice` cuando el producto ingresa o se edita. El borrador online conserva tanto los importes netos para su cálculo interno como el snapshot público exacto; su adaptador copia ese snapshot al crear o actualizar el pedido. Recuperar, pausar, volver a guardar y facturar transportan los importes pactados sin volver a redondearlos ni reconstruirlos. En una instalación enrolada, crear un pedido desde una venta local pasa por el proxy autenticado de Edge hacia el mismo writer de la API y solo después limpia el borrador SQLite confirmado.

## Alcance y aislamiento

- `BusinessId` delimita el pedido y todas las consultas. El `TenantId` se obtiene de la identidad autenticada y de `Businesses`; no se repite en las tablas comerciales que ya quedan determinadas por `BusinessId`.
- `Auraly.Contracts.Orders`, `Auraly.Domain.Orders` y `Auraly.Application.Orders` forman el límite del módulo.
- `Auraly.Infrastructure.Persistence` implementa almacenamiento SQL; Orders no consulta tablas internas de Sales directamente.
- La API compone los módulos mediante servicios de aplicación.

## Persistencia

Se conservaron y unificaron las tablas existentes:

- `Orders`: encabezado creado por bot o integración, cliente y valores comerciales.
- `OrderItems`: líneas comerciales sin columnas tributarias.
- `OrderClaims`: arrendamiento breve que evita recuperar simultáneamente el mismo pedido en dos ventas.
- `OrderInvoiceLinks`: relación única pedido–factura y factura–pedido.
- `OrderInvoiceBatchReceipts`: operación durable e idempotente para facturar selecciones de hasta 50 pedidos.
- `SalesDrafts.SourceOrderId`: identifica el pedido recuperado en una venta web.

Las restricciones SQL garantizan un único vínculo por pedido, un único vínculo por documento y una única operación por `BusinessId + IdempotencyKey`.

La captura comercial y la pública consultan el recibo anterior en
`SellerOrderReplay`. El procedimiento busca los dos valores exactos en el índice
único de sede y clave, bajo el bloqueo por clave que ya obtiene el capturador.
Así una solicitud conserva su recibo idempotente sin esperar la escritura de
otro pedido mientras se asigna el consecutivo compartido de la sede.

Todo pedido conserva `CustomerId + PartySiteId` como un par: ambos nulos para
consumidor final o ambos informados para un cliente. En los pedidos capturados
por vendedor (`Source=1`), los contratos web y PWA exigen la sede explícita y
el writer valida en la misma operación que esté activa y pertenezca al cliente
y negocio; el runtime no inventa ni resuelve una sede principal. La migración
previa al DACPAC es el único propietario de la compatibilidad histórica: asigna
la sede principal a los pedidos con cliente ya existentes antes de activar la
restricción física, sin reconstruir por nombre ni dirección.

## Casos de uso

### Consultar

Las consultas son paginadas en servidor y combinan número, cliente, producto, estado, fuente, fechas y usuario creador (`createdByUserId`). El creador se resuelve desde `Orders.CapturedByUserId`; para productores históricos sin ese campo se conserva la identidad `createdBy` del JSON válido, sin inferirla del vendedor, editor ni usuario que factura. `onlyMine` y el usuario seleccionado se intersectan. Un pedido de otro negocio o tenant nunca se devuelve.

`OrdersWorkspace`, compartido por dashboard y POS, muestra el creador y la fecha/hora original debajo del número; si no existe identidad se muestra «Usuario no registrado». El selector de usuarios consume la proyección paginada canónica `Parties.role-options` con rol `User`. Conteo y página usan los mismos predicados en un único comando; se resuelve el nombre del creador y el número de líneas únicamente para la página seleccionada. Presupuesto de lista: menos de un segundo para primera y segunda página con 2.000 pedidos, sin consulta por fila ni cambios en captura, facturación o inventario. La regresión SQL con 2.000 pedidos midió 32,3 ms en primera página y 37,1 ms en segunda: un comando de lista, con autorización compartida aparte. Verifica aislamiento, identidad tipada e histórica, intersección con `onlyMine`, conteo estable y página vacía fuera del rango. La prueba de navegador confirmó filtro, nombre y fecha original en la tabla compartida.

### Recuperar uno

1. La caja reclama temporalmente el pedido.
2. Obtiene el detalle desde Auraly Server.
3. Hidrata el borrador online desde la fotografía del pedido, sin consultar ni exigir que el producto siga activo o vendible.
4. Conserva código, nombre, unidad, cantidad, precio público, descuentos, costo, impuesto, moneda y total bruto del pedido.
5. Importa todas las líneas de forma atómica en el borrador del servidor; nunca deja media venta visible.
6. Impide mezclarlo con productos o con otro pedido ya presente.

Recuperar es una hidratación literal, no una reprificación ni una revalidación del catálogo. Solo una mutación comercial posterior de la línea vuelve a invocar el coordinador común y aplica las reglas vigentes.

La captura debe estar vacía tanto en web como en SQLite, aunque sus productos
provengan de otro pedido. La UI deshabilita recuperar y el writer lo valida bajo
la transacción existente. Un rechazo no borra líneas ni libera el reclamo del
pedido actual; en web la liberación de otros reclamos ocurre solamente al importar
con éxito, en esa misma transacción. La compensación verifica el borrador activo
antes de liberar un reclamo adquirido por un intento fallido, para no liberar el
de un intento concurrente que sí terminó. Son operaciones por conjunto, sin
consultas adicionales por línea ni cambios del contrato de facturación o esquema.

Desde el POS, `Guardar pedido` exige cliente. Si el borrador todavía no lo tiene,
abre primero el selector; seleccionar el cliente pasa por el motor canónico de
precios para aplicar su lista o canal y solamente después guarda el pedido con el
borrador revalorizado. Esta reprificación pertenece a la captura inicial y no se
ejecuta al recuperar un pedido.

Crear un pedido no bloquea la captura por disponibilidad. En la transacción de
guardado, el motor intenta reservar únicamente líneas que manejan inventario. Si
la bodega no permite negativos y una línea completa no alcanza, esa línea no se
mueve parcialmente y el pedido completo queda `InReview`; las líneas suficientes
sí quedan reservadas. Al editar la revisión se identifican solamente las líneas
pendientes, con cantidad solicitada y disponible, para reducirlas o eliminarlas.
Productos sin control de inventario y bodegas que permiten negativos no generan
revisión por existencia.

En web, el pedido recuperado hidrata el borrador online. En un equipo instalado,
Edge reclama el pedido en el servidor e hidrata atómicamente el borrador SQLite
con el snapshot cerrado, sin reprificar ni validar de nuevo catálogo o existencia.
Ese borrador es sólo el trabajo local de la caja: guardar o facturar vuelve por
el proxy al writer o al motor canónico del servidor. El servidor vincula el
pedido en la transacción operacional y libera el claim; el pago se procesa por
el motor contable canónico. Un reintento no duplica factura, pago, inventario ni
vínculo.

La preparación inicial del POS descarga clientes por páginas y cada registro
incluye todas sus sedes activas en el mismo payload. El snapshot SQLite conserva
esa colección y la búsqueda local devuelve una opción por `PartySiteId`. Al
guardar como pedido desde una venta local, el cliente web envía directamente a
la API `CustomerId + CustomerPartySiteId` y las líneas ya redondeadas; Edge solo
limpia el borrador local después de recibir la confirmación autoritativa. El
snapshot offline del vendedor conserva además el nombre de la sede para poder
renderizar el historial sin una resincronización.

### Inventario del pedido

Los pedidos públicos conservan modalidad y bodega de origen y reutilizan el procedimiento de captura existente. El enlace de WhatsApp abre el detalle autorizado por sede. Aceptar desde la lista o el detalle reserva existencias propias en `PED` y envía los productos con estación asignada a Comandas. Los faltantes quedan en revisión cuando la bodega prohíbe negativos. Una nueva validación mueve solo la cantidad pendiente. El reintento de la misma versión conserva el resultado. El pedido aceptado utiliza el estado comercial **Disponible** en los motores existentes. Pedidos muestra **En preparación** o **Listo para entregar** según Comandas. Cancelar antes de la emisión devuelve exactamente la reserva al origen y cancela las comandas activas. Un pedido aún por aceptar se puede cancelar sin afectar existencias.

El menú público, Mis rutas y Punto de venta usan la misma serie `PED` de la sede en la transacción que guarda el pedido. La captura de vendedor y caja obtiene el número después de completar la reserva, para acortar el bloqueo del consecutivo. Las comandas térmicas de recogida muestran nombre y teléfono del pedido. Las de domicilio incluyen también la dirección. El receptor usa los datos de contacto guardados en el pedido y conserva el encabezado de mesa para cuentas de salón. La aceptación carga encabezado bloqueado y renglones en un solo viaje SQL y devuelve el estado confirmado al listado. La reserva usa el asignador operativo compartido y procesa el mismo documento inmutable que acaba de persistir. La reserva y el registro de comandas siguen en la misma transacción.

En Mis rutas la bodega configurada en la sede activa llega en el contexto de
ejecución autorizado. Se usa para el catálogo y la captura. El writer valida
el origen de una captura online dentro de la lectura actual del pedido. Un
pedido ya guardado o en la cola local conserva la bodega con la que se capturó.
Después de publicar, los teléfonos deben abrir Mis rutas con conexión una vez
para guardar el contexto actualizado. Si cambia la bodega de una sede, la
preparación de catálogo y existencias se hace para la nueva bodega.

La reserva y su consumo nunca se fragmentan ni se reconstruyen durante la factura:

- al confirmar el pedido, una sola `WarehouseTransfer` multilínea mueve todos los
  productos inventariables desde la bodega de venta hacia la bodega sistema `PED`;
- al facturar, el orquestador solo entrega `SourceOrderId` al motor canónico; no
  consulta disponibilidad ni prepara, libera o vuelve a trasladar inventario;
- dentro de la transacción canónica de la factura, el procesador registra `Sale`
  directamente contra la bodega `PED` indicada por `Orders.OrdersWarehouseId`.
  La cancelación del pedido sí devuelve la reserva a la bodega de venta.

Una edición reemplaza el detalle pero mueve inventario por diferencia agregada:
si una cantidad no cambia no crea traslados; los aumentos producen como máximo
una transferencia multilínea `VEN -> PED` y las disminuciones como máximo una
`PED -> VEN`, dentro de la misma transacción. El presupuesto del endpoint de
actualización es menor a un segundo para una edición sin cambio de reserva. Si
el pedido confirmado conserva la misma identidad comercial, líneas y reservas,
el writer actualiza únicamente los metadatos y su trabajo durable de reportería;
no vuelve a resolver catálogo, disponibilidad ni reemplaza el detalle.

### Facturar varios

Una selección produce una factura independiente por pedido. La operación completa tiene idempotencia durable, conserva progreso y devuelve resultado por pedido. Un pago ya confirmado por el pedido se registra como transferencia; de lo contrario se usa el medio seleccionado. Nunca se fusionan pedidos en una sola factura.

La API y la interfaz limitan cada lote a 50 pedidos. La selección masiva conserva
ese límite visible para que el usuario no prepare una solicitud que el servidor
rechazará. `Imprimir al facturar` está activo de forma predeterminada y puede
desmarcarse antes de emitir; esta preferencia sólo omite la vista previa o la
impresora física y nunca cambia checkout, numeración, cartera, inventario ni el
envío fiscal.

La vista distingue `De contado` y `Crédito`. `De contado` exige una forma monetaria activa del catálogo del tenant, habilitada para ventas; el filtro excluye el tipo técnico `Credit` antes de paginar, tanto en SQL Server como en el catálogo SQLite de la instalación. Para `Crédito`, el mismo `POST /api/commerce/v1/orders/invoice` registra primero el recibo idempotente y ejecuta una validación agrupada de todos los clientes y del valor acumulado de sus pedidos; es una sola consulta SQL para la selección completa. Si un cliente no tiene crédito habilitado o el valor agregado supera su cupo disponible, la respuesta identifica los clientes rechazados y el recibo queda finalizado para que un reintento devuelva exactamente la misma decisión, sin repetir lecturas. No crea borrador, liberación de inventario, factura ni cartera. Si todos cumplen, los pedidos se emiten uno por uno con idempotencia independiente.

La prevalidación masiva no reemplaza la validación transaccional. Cada pedido a crédito envía `OnlineSalesCreditTerms` al checkout de ventas existente, que vuelve a validar el saldo bajo bloqueo y genera la cuenta por cobrar por el canal canónico. No existe un writer ni una ruta de cartera específica para pedidos.

Antes de la secuencia de emisión individual, `OrdersWorkspace` valida la selección
completa una vez mediante `/orders/invoice/credit-validation`. La consulta agrupada
pertenece al mismo propietario canónico de crédito; cada checkout conserva la
validación transaccional del saldo. La regresión de navegador comprueba una
prevalidación para todo el lote a crédito y ninguna para efectivo.

El camino exitoso carga encabezados y líneas de toda la selección en una sola
lectura acotada. Luego conserva la transacción independiente de cada pedido,
pero reutiliza el borrador limpio que devuelve el checkout, el snapshot completo
que devuelve la recuperación y el material fiscal ya resuelto para la misma
autorización. El progreso durable se guarda al fallar, al finalizar y cada cinco
resultados; no se hace una escritura redundante por documento. Así se preservan
recuperación e idempotencia sin introducir lecturas N+1 ni refetches del estado
que el motor canónico ya produjo.

Si SQL Server revierte por interbloqueo el cierre de un pedido después de aceptar
su comprobante, el almacén reintenta únicamente esa transacción con el mismo
pedido, operación y documento. Usa el mismo límite de cuatro intentos que la
preparación y deja salir cualquier otro error. El camino exitoso conserva un
solo cierre y el motor de emisión se invoca una sola vez.

La sede elegida atraviesa sin reinterpretación `Orders`, el borrador recuperado,
`SalesDocuments.CustomerPartySiteId`, `Receivables.PartySiteId` y las proyecciones
de ventas, líneas, servicios y pedidos comerciales. Los reportes históricos se
completan únicamente desde sus documentos y pedidos canónicos durante el
post-despliegue; no consultan nombres o direcciones para adivinar identidades.

## Seguridad

Permisos mínimos: `orders.read`, `orders.recover`, `orders.invoice`, `orders.cancel` y `orders.override-pricing`. Facturar también exige `sales.create`.

La web conserva el JWT del usuario y los endpoints `/api/commerce/v1/orders/**`. En el POS instalado, lista, detalle, reclamo, recuperación, renovación, liberación, creación, actualización, impresión y facturación entran por el único `PosEdgeClient`; el host exige el permiso local y reenvía al mismo endpoint canónico autenticado como dispositivo enrolado. El adaptador no contiene reglas de negocio. Si la API no está disponible, la interfaz informa que Pedidos requiere conexión y conserva el borrador que todavía no haya sido confirmado.

## Experiencia

`/dashboard/orders` y el panel embebido de `/pos` reutilizan `OrdersWorkspace`:

- tabla moderna y paginada;
- filtros combinables;
- selección múltiple y facturación por lote;
- control explícito `Imprimir al facturar`, activo por defecto;
- detalle lateral;
- recuperación de un solo pedido;
- modo compacto dentro del POS;
- expansión a espacio completo sin abandonar la venta.

El perfil operativo de vendedor ruta consume la misma consulta canónica desde
la pestaña `Pedidos` de su recorrido diario. La vista filtra por bodega, usuario
autenticado y límites UTC del día operativo, y permite abrir el mismo detalle de
líneas sin navegar fuera del recorrido. Los atributos heredados de un pedido se
leen únicamente cuando contienen JSON válido; una carga histórica malformada no
puede derribar ni la lista ni el detalle. El cliente web sólo presenta mensajes
de problema JSON controlados y nunca imprime una página HTML de error dentro de
la interfaz.

La búsqueda en vivo del catálogo de captura solicita una sola página de diez
productos por interacción, después de 250 ms de espera, y muestra únicamente
nombre, código, referencia, unidad, existencia y precio resuelto. Al llegar al
final visible solicita automáticamente las siguientes diez filas; no descarga el
catálogo completo ni hace enriquecimiento por producto. El presupuesto del
camino servidor es menor a un segundo. La preparación offline sigue siendo una
operación explícita y separada que descarga páginas grandes para instalar un
snapshot completo; nunca se ejecuta al buscar o abrir el selector en línea.

Los cambios tributarios dentro del pedido continúan fuera de esta rebanada:
pertenecen deliberadamente a la factura y deben entrar por el motor fiscal
canónico, no como campos o contratos paralelos en pedidos.

### Evidencia del pago de contado (2026-11-17)

Seleccionar una forma de tarjeta débito o crédito abre la captura compartida con
pagos de ventas y cartera: franquicia del catálogo vigente y número de aprobación.
Transferencia abre esa misma superficie de soporte para referencia y nota opcional;
la cuenta bancaria proviene de la forma seleccionada. Efectivo no abre un modal.
Guardar o cancelar datos sólo modifica el borrador de la vista: no crea pagos,
partidas ni facturas. Cancelar sin completar exige capturar los datos antes de emitir.
`Datos del pago` permite revisar el soporte sin cambiar la forma. Cambiar de forma
elimina el soporte anterior; crédito a plazo no envía un tender monetario.

En móvil la condición de pago ocupa una fila completa y conserva ambos botones
sin encoger su texto. En pantallas mayores usa su ancho natural y la barra
distribuye los controles en las filas necesarias. El selector de forma conserva
su desplegable amplio. Estas adaptaciones no cargan datos adicionales; la
verificación visual espera la página cargada y comprueba también los límites
de cada botón, no solamente la ausencia de scroll horizontal.

`OrdersWorkspace` sirve dashboard y ambas vistas del POS. Transmite el tipo real,
la identidad nativa y el soporte a `PosClient.invoiceOrders`; online y Edge envían
el mismo `InvoiceOrdersRequest`. `OrderBatchService` entrega la evidencia a
`OnlineSalesPayment` y el checkout canónico conserva la validación y persistencia.
El pedido previamente confirmado como pagado conserva su origen y no recibe los
datos de tarjeta seleccionados para el lote. Esta condición preexistente corresponde
al checkout conversacional: `PrepareCommerceCheckoutOperation` vincula un
`PaymentTransaction`, `OrderPaidCheckoutFulfillmentHandler` confirma el pedido y
`SqlOrderStore` consulta el estado de esa transacción. No significa que la captura
operativa de pedidos cobre al cliente ni autoriza añadirle un paso de pago. En el
flujo operativo de despacho el transportador declara el medio al entregar y la
aplicación financiera espera la conciliación administrativa. No hay motor ni
writer nuevo.

Al emitir desde el lote, `PaymentAlreadyConfirmed` transporta ese hecho existente
desde la lectura autoritativa del pedido hasta la confirmación del checkout
canónico. El store lo contrasta con la transacción de pago de la misma sede en
su consulta y transacción habituales. Si existe un vínculo de pago pero la
transacción no pertenece a esa sede, se rechaza la emisión; no se interpreta la
inconsistencia como un pedido sin cobro. La decisión vigente devuelve todas las
nuevas emisiones a `Session`, también al recuperar un pedido en POS. Una forma
de crédito configurada como cartera domicilio abre la deuda y no representa
efectivo recibido por el facturador. Los documentos históricos ya aceptados con
`Dispatch` conservan su fuente inmutable; no se reclasifican por inferencia. No
se copian cuentas ni se crea un segundo cobro.

Decisión final del usuario del 18 de noviembre: conservar la recuperación y
facturación habituales de Pedidos, tanto desde POS como desde Pedidos. Se retiró
la propuesta de bloquear la recuperación por un pago registrado en el bot y su
implementación provisional, antes de publicar. `OrderRecoveryService` y la
importación recuperaron su comportamiento anterior; no se cambia la integración
del bot ni se eliminan vínculos históricos ni se altera su tratamiento económico
como parte de esta decisión. No se añade otro lector, estado o ruta de emisión.

La revisión del productor detectó que el adaptador de Pedidos interpretaba `2`
como confirmado y `3` como fallido. La autoridad es
`Auraly.Platform.Domain.Enums.PaymentTransactionStatus`, persistido por EF como
entero: confirmado es `1`, fallido `2` y reembolsado `3`, desde su versión inicial.
La lectura del detalle/lote usa ese enum, y los filtros de pendiente y la
validación de crédito reciben su valor canónico como parámetro. No se mantienen
otra numeración ni condiciones por versión, tenant o fecha. Un estado desconocido
falla explícitamente, no se convierte silenciosamente en un pedido impagado.
Esta corrección de lectura no renumera transacciones ni modifica documentos,
pagos, inventario, cartera o asientos históricos. Los documentos emitidos antes
del cambio conservan sus fuentes; una revisión histórica debe identificar casos
concretos antes de proponer cualquier ajuste, sin reintentos ni reparaciones
automáticas.

Reconocer el estado confirmado tampoco autoriza inventar el importe recibido.
La misma consulta transaccional devuelve importe en centavos y moneda del pago
de la sede. Antes de guardar la emisión se contrastan con los medios preparados
y la moneda de las líneas. Una diferencia rechaza la emisión sin abrir cartera,
registrar un ingreso mayor, convertir moneda ni crear un anticipo. Requiere
revisar el cobro o los valores pactados, sin un proceso económico nuevo.

Evidencia del 18 de noviembre en `work/release-preparation-current`:
`confirmed-order-amount-verified.trx` aprueba doce casos de estado canónico,
aislamiento por sede, cuatro formas configuradas, venta a crédito, repetición
sin duplicados y rechazo de un pago insuficiente o de otra moneda. Los dos
rechazos conservan el pago original y no crean emisión, asiento, movimiento de
inventario ni movimiento de dinero. El build de backend terminó sin errores ni
advertencias. La lectura de estado, importe y moneda amplía la consulta de
origen existente: no agrega viajes SQL ni consultas por línea. Este resultado
no certifica la recuperación editable de un pedido con pago confirmado ni el
despliegue de este corte.

La auditoría posterior reforzó el rechazo de un vínculo de pago ajeno a la sede.
`confirmed-order-ownership-verified.trx` aprueba siete casos focalizados: los
cinco estados/alcances del pago, la emisión independiente de dos pedidos con
reintento y el total cerrado de una cantidad fraccionaria. El vínculo ajeno se
rechaza sin emisión ni efectos financieros o de inventario. El nuevo control
usa el mismo resultset; el build conservó cero errores y advertencias. Esta
ejecución se solapa con la anterior y no se suma como casos distintos.

Las propiedades opcionales `CardFranchiseCode` y `ApprovalNumber` integran la huella
sólo cuando están presentes. Los comandos históricos sin esos campos conservan
su huella; cambiar la aprobación bajo la misma clave es un conflicto y repetir
un comando terminado devuelve su resultado sin nuevos efectos.

Presupuesto: una página de diez formas por apertura/búsqueda/página (conteo y
filtrado dentro del mismo comando); una consulta de franquicias al abrir tarjeta,
con caché por tenant/sede de cinco minutos. No hay consulta por pedido, polling
ni escritura al guardar el modal. Se mantiene el límite de 50 facturas con
transacciones independientes y la frontera existente entre emisión e impresión.
API, Edge y administración deben publicarse con el contrato ampliado antes de
habilitar esta captura. El rollback usa binarios compatibles con las solicitudes
y recibos ya aceptados; no borra soportes ni pagos para volver atrás.
