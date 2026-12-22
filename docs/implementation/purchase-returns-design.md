# Rebanada: devoluciones de compra

## Decisión

Una devolución de compra es un documento compensatorio `PurchaseReturn` con numeración Auraly `DCP`. Nunca edita ni elimina la entrada `GoodsReceipt` confirmada. Una reversión total de la entrada se expresa devolviendo todas las cantidades aún disponibles; no existe un segundo agregado que duplique esa responsabilidad.

La devolución se captura y confirma en línea. El servidor toma descripción, costo, impuesto, tratamiento tributario y valores monetarios desde las líneas inmutables de la entrada original. El cliente solo indica línea original, cantidad, motivo y observación.

## Notas de proveedor y correcciones del 19 de diciembre de 2026

La pantalla abre en **Devoluciones realizadas**. El botón **Nueva devolución** abre el formulario con sus tres tipos y carga el selector de compras cuando corresponde. El historial reúne devoluciones de productos y notas por valor vigentes de la sede. Busca por consecutivo, entrada, factura o nombre del proveedor y combina el proveedor del selector canónico con el rango de fechas de devolución. El servidor aplica los mismos filtros al conteo y a la página, ordena con desempate estable y consulta los estados contable y fiscal después de paginar. La página inicial contiene hasta 25 filas y el máximo es 100.

El detalle usa el mismo diseño que devoluciones de venta. Muestra la tabla de
productos cuando hay líneas y un resumen con base, impuestos, total y aplicación
contable. Los valores proceden de la devolución ya guardada.

El objetivo local para el historial es una página de 25 filas en menos de dos segundos con 1.000 devoluciones en la sede. Página y conteo comparten un comando. Si se filtra por fechas, un comando adicional obtiene la zona horaria de la sede para acotar el rango sin transformar la columna de fecha. Consultar el detalle usa un comando por devolución abierta.

La consulta real del historial, probada con 1.000 notas sintéticas en una transacción local revertida, devolvió 25 filas por página. La primera lectura tomó 1,14 s. Cuatro repeticiones de las páginas primera y segunda tardaron entre 27 y 73 ms por página.

**Ver detalle** y **Reimprimir** leen la devolución registrada, incluidas sus partidas históricas e importes contabilizados cuando existen. El historial distingue la aceptación, la contabilización pendiente, los efectos comerciales aplicados sin asiento y el asiento contabilizado. La copia operativa usa la impresión habitual del navegador y se puede obtener desde cada fila. El editor reutiliza la captura original. La operación `PurchaseReturn` del maestro de motivos alimenta las dos modalidades. Se requieren los permisos de consulta, creación y confirmación para editar.

**Nueva devolución** abre un solo editor. El tipo determina si se elige una compra o se captura el descuento por valor. Abrir una entrada del listado lleva al mismo editor con la compra seleccionada. El motivo queda en el encabezado de la captura y la observación junto al resumen del importe.

- Una nota por valor documenta un descuento general en COP. Exige proveedor y sede del tercero, centro de costo, importe positivo y motivo activo. Se puede elegir una obligación del mismo proveedor y sede. Aplica primero al saldo de esa obligación y genera saldo a favor por la parte restante. Sin obligación elegida, el valor completo queda a favor. No tiene compra de origen, productos, inventario ni IVA. No reduce una factura elegida por inferencia.
- Una devolución física conserva la compra y el proveedor. El editor devuelve a cada renglón su cantidad anterior disponible para el cálculo. El servidor valida contra las demás devoluciones vigentes bajo bloqueo. El valor se calcula con los importes históricos y las cantidades corregidas.
- Cada corrección genera otra DCP con `ReplacesReturnId` único. La original, sus líneas, asiento y movimientos permanecen como evidencia. Solo se corrige la revisión vigente contabilizada, sin nota de ajuste DIAN, en períodos abiertos, con saldo a favor íntegro y sin reservas. Una nueva clave sobre una revisión sustituida entra en conflicto. Reintentar con el mismo identificador, clave y contenido recupera la aceptación.
- El handler documental registra en un lote la entrada compensatoria al costo de la salida original y las nuevas salidas. El procesador contable restaura la reducción de deuda, cancela el crédito íntegro anterior, aplica la nueva distribución y agrega al asiento las contrapartidas del asiento anterior. En una segunda corrección solo revierte las líneas propias de la última versión. El índice financiero y el asiento se guardan en la misma transacción del procesador.
- El proyector de compras sustituye los hechos derivados de la versión anterior. El informe de obligaciones calcula el efecto de las transacciones y detalla en notas y ajustes las devoluciones vigentes al corte. La porción que abrió saldo a favor se identifica aparte y jamás se vuelve a restar de la deuda.

## Flujo conectado

```text
Admin web
  -> POST /api/commerce/v1/purchase-returns/confirm
  -> PurchaseReturns + PurchaseReturnLines
  -> DocumentProcessingJobs (secuencia estricta por Business)
  -> RabbitMQ / publicador configurado
  -> SqlPurchaseReturnDocumentHandler
       -> salida de InventoryMovements al costo original
       -> AccountingPostingJobs
       -> ServerOutboxMessages
  -> PurchaseReturns.Processed
  -> AccountingProcessingCoordinator / SqlAccountingPostingProcessor
       -> crédito sobre Payables
       -> excedente en SupplierCredits
       -> PurchaseReturnFinancialEffects + asiento
```

El inventario, el trabajo contable y el outbox del handler se guardan en la transacción documental. CxP, saldo a favor, efecto financiero y asiento se guardan juntos en la transacción del motor contable; el handler documental no escribe saldos financieros. Un error de existencia o valorización revierte la transacción documental y conserva el documento pendiente/reintentable según la política del motor; no se salta el orden del negocio.

## Cantidades y redondeo

- La suma de devoluciones aceptadas de una línea nunca supera lo recibido.
- La comprobación usa aislamiento serializable y bloqueos de actualización.
- Una devolución parcial prorratea los valores de la línea original.
- La última devolución toma el remanente monetario exacto, evitando residuos por redondeo.
- El costo de inventario reconocido es el costo de adquisición de la entrada: neto más IVA capitalizable cuando aplique.
- Productos sin manejo de inventario no generan movimiento físico; su contrapartida permanece como gasto de compra.

## Cuentas por pagar

1. Se aplica la devolución al saldo pendiente de la CxP original hasta agotarlo.
2. Si la devolución excede ese saldo o la entrada no tenía CxP, se crea un saldo a favor en `SupplierCredits`.
3. `PurchaseReturnFinancialEffects` conserva cuánto se aplicó a cada resultado.
4. No se modifica `OriginalAmount`; la historia se explica mediante una transacción `Credit`.

## Contabilidad

La devolución invierte los componentes reales de la entrada:

- débito a cuentas por pagar por el valor aplicado;
- débito a saldos a favor con proveedores por el excedente;
- crédito a inventario por bienes controlados;
- crédito a compras no inventariables;
- crédito a IVA descontable.

El asiento usa el mismo centro de costo predeterminado y las mismas reglas de periodo y mapeo del motor contable existente. Si falta configuración, queda en `AccountingPendingConfiguration`; el documento comercial e inventario no se pierden.

## Seguridad

El editor permite registrar productos de una compra, productos sin compra
asociada y notas crédito por valor. La devolución directa exige existencias
reales en la bodega y sale al costo promedio del ledger. El importe reconocido
abre un saldo a favor del proveedor y la diferencia se registra en
`PurchaseReturnValuationDifference`. La nota por valor registra únicamente el
saldo a favor y su contrapartida automática cuando se captura sin obligación.
También admite una obligación del mismo proveedor y sede, con aplicación
primero al disponible y saldo a favor por el excedente. Ambos casos requieren
proveedor, sede del proveedor y un centro de costo elegible.

Las nuevas notas usan Cuentas automáticas para `SupplierCreditsReceivable`
y `SupplierCommercialDiscount`. El auxiliar de saldo a favor requiere la
función `SupplierAdvance`. El descuento comercial requiere una asignación
explícita del auxiliar elegible y el asiento guarda la cuenta aplicada. Los
documentos históricos conservan sus auxiliares. La devolución contra una compra
aplica primero al pendiente de esa compra y genera saldo a favor por el remanente.

Para devoluciones vinculadas, el documento conserva el importe fiscal y aplica
al saldo el neto de retenciones. Las retenciones usan las bases y auxiliares de
la compra original y conservan la proporción de las devoluciones parciales.
La devolución vinculada presenta el centro de costo del origen en el mismo
selector bloqueado que se habilita en una nota o devolución sin compra. Para
históricos sin centro en la cabecera, usa el centro único demostrable del
asiento original.

Permisos backend:

- `purchasing.purchase-returns.read`
- `purchasing.purchase-returns.create`
- `purchasing.purchase-returns.confirm`

Business y Tenant se obtienen del usuario autenticado y se verifican contra la entrada. La interfaz solo mejora la experiencia; el servidor vuelve a validar todo.

## Deliberadamente pendiente

- Los cruces de `SupplierCredits` implementados y sus límites se rigen por [comprobantes abiertos](accounting-open-vouchers-design.md); no existe otro aplicador en devoluciones.
- Una anulación independiente de la corrección vinculada de una nota interna.
- Devoluciones offline.
- Integración de una nota del proveedor como artefacto fiscal recibido.

## Devoluciones, notas y ajustes de cartera

Compras y Ventas conservan su propia captura e historial y comparten la
estructura del formulario: tipo, tercero, origen, motivo, observación, centro
de costo y resumen de efectos. El acceso desde el documento original abre ese
mismo editor con su contexto. El tipo determina qué selectores y qué importes
se muestran.

En Compras se mantienen tres tipos: productos de una compra, productos sin
compra relacionada y nota por valor. Una devolución vinculada toma centro de
costo, bodega, líneas y valores históricos de la recepción. Una salida sin
compra usa la bodega elegida, el costo del ledger y el importe reconocido por
el proveedor. Una nota por valor captura el descuento o bonificación sin
movimiento de inventario. El resumen muestra el importe aplicado a la
obligación y el saldo a favor con el auxiliar de Cuentas automáticas. El dinero que devuelva
el proveedor se registra mediante el recaudo correspondiente.

En Ventas hay dos tipos, **Devolución de productos** y **Nota crédito
por valor**, vinculados a la venta. Para devolver productos se escriben las
cantidades o se pulsa **Devolver todo lo disponible**. Esta acción carga el
remanente de cada línea. Los cargos facturados se revisan por separado. La
nota por valor ajusta el importe y conserva las cantidades.

El formulario muestra el tratamiento fiscal en solo lectura, determinado
por el documento de origen y el motivo. La captura vinculada muestra el
centro de costo y el tipo de soporte de la operación original. En una venta con factura electrónica,
la devolución o el ajuste de valor de esa factura genera la nota crédito
electrónica vinculada. Un comprobante interno de venta genera una devolución
o ajuste interno. En una compra facturada por el proveedor, el proveedor
emite la nota crédito. Si el origen es un documento soporte electrónico
emitido por la empresa, corresponde su nota de ajuste. Elegir una obligación
para aplicar un descuento general no cambia por sí solo el origen fiscal.

Si la operación requiere emisión electrónica y faltan los datos fiscales
del original o la configuración vigente del emisor, la confirmación devuelve
el motivo y conserva el formulario. El motor documental vuelve a comprobar
los datos antes de completar una devolución electrónica de venta. Si los
datos cambiaron después de aceptar, conserva el trabajo en el motor existente
y revierte la transacción del procesamiento. El historial distingue la
confirmación comercial de la validación por la DIAN. La vinculación con una
factura aceptada como título valor requiere identificar ese estado antes de
emitir y queda pendiente de implementación.

El alcance de las cantidades y el motivo fiscal se determinan por separado.
Si se vendieron diez unidades y ya se devolvieron dos, devolver las ocho
restantes solo acredita el remanente. Agotar las cantidades disponibles no
implica anular la factura. Una anulación fiscal por error de facturación,
como una factura electrónica duplicada, conserva su tratamiento desde la
factura de origen y evita una entrada ficticia de mercancía. El formulario
de devoluciones no ofrece la anulación como tercer tipo. Antes de confirmar
se muestra el efecto fiscal que corresponda. Se debe verificar el motivo
guardado y enviado en el XML para cada caso.

Una misma nota debe poder reducir el saldo de la factura y resolver el
excedente con saldo a favor o reembolso limitado al dinero efectivamente
cobrado y todavía disponible. El historial y el comprobante muestran cada
importe aplicado al confirmar.

El ajuste interno de cartera conserva su caso de uso para correcciones de
saldos que carecen de un ajuste comercial, como una apertura migrada. La
disminución por nota o devolución entra por el documento comercial. Los dos
casos reutilizan el motor contable y los movimientos de cartera existentes.
El documento de origen fiscal y la obligación que recibe una aplicación son
datos distintos. Los históricos conservan su tipo, fecha, asiento y vínculos.

El diseño requiere comprobar impuestos y retenciones históricas, remanentes de
redondeo, aplicación de saldos a favor, notas parciales concurrentes, pagos
aceptados, período cerrado y corrección con movimientos vinculados. La edición
posterior de una nota interna conserva el original y valida que sus efectos
tengan reversión segura. La nota electrónica validada conserva su evidencia y
se trata según el mecanismo fiscal aplicable. La referencia histórica, el
estado fiscal y la representación impresa deben coincidir con el documento
procesado.

La reserva de una devolución aplicada a cartera usa el neto del snapshot de
retenciones de la devolución. La lectura se hace en la consulta de disponibilidad
existente, con la clave del documento y su tipo. Las devoluciones sin retenciones
reservan el total. La nota por valor de venta conserva la cantidad y
la devolución mixta aplica primero a cartera y reembolsa solo el excedente
que aún esté disponible entre los pagos efectivamente cobrados.

La consulta de la compra usa `accounting.ObligationAvailability` para
estimar el abono y el saldo a favor descontando los pagos reservados.
Cuando hay retenciones, descuentos financieros o corrección de una nota
procesada, el importe bruto no basta para proyectar el neto. En esos casos
el historial muestra el resultado contabilizado. El auxiliar que identifica
el saldo a favor se lee desde la configuración automática.

## Preparación para trazabilidad de origen — 2026-10-23

La atribución FIFO aprobada pertenece al ledger y al diseño de cargos posteriores
de [recepciones](goods-receipts-design.md). Este prerrequisito agrupa el camino
existente de devoluciones de compra; todavía no crea asignaciones por origen ni
habilita revisiones posteriores de costo.

`SqlPurchaseReturnStore` obtiene en una lectura el conjunto solicitado de líneas
y devoluciones previas, conservando el bloqueo de la recepción y sus rangos,
orden original, validación de faltantes y `PurchaseReturnCalculator` para cantidades
y residuos. Cabecera y partidas se guardan juntas con tipos y escalas del esquema.
Consecutivo y secuencia delegan al `SqlOperationalDocumentAllocator` existente,
sin aprovisionar una serie ausente. Se conservan los errores de serie ausente o
agotada. La aceptación mantiene una salida de rollback y conserva la causa SQL.

`SqlPurchaseReturnDocumentHandler` envía las partidas ordenadas a
`SqlInventoryLedgerWriter.PostBatchAsync`: una lectura y una escritura del ledger
por documento, con el mismo costo original y valoración `SpecifiedCostIssue`.
Inventario, CxP, contabilidad, reporting y outbox mantienen los motores y tablas
anteriores. No hay otra fórmula de promedio, balance editable o job de devolución.

La captura web conserva el ID y la fecha del primer envío al reintentar, congela
los campos durante la petición y presenta el error del contrato. El acuse dice
«confirmada y enviada al motor». Un replay ya `Processed` devuelve su aceptación
autoritativa sin volver a publicar; uno todavía `Accepted` conserva la señal
necesaria para terminar el trabajo existente.

La regresión reprodujo 48/124 comandos para una/veinte partidas. Con el lote hizo
46/46, manteniendo cantidades, valor de inventario, CxP, límite operacional de dos
segundos y replay sin otra escritura física. Pasaron primero siete casos de
devolución y después 40 de devoluciones, recepción y ledger. La prueba adicional
corrompe la última partida de veinte después de preparar la cabecera: falla el
CHECK original, no queda cabecera, partida ni job, y el mismo comando termina una
sola vez al repetirse sin el fallo. Tres casos de señales prueban aceptación,
replay pendiente y replay terminado; este último falló antes y pasó con el guard.
La comprobación real de navegador pasó dos veces, la última con el aislamiento
de contexto de la vista: una respuesta 503 simulada después de que la API/SQL
aceptara el documento conserva la captura; el segundo envío lleva el mismo ID,
fecha y cuerpo, y recibe el replay de esa devolución. Se verifican diez unidades
recibidas, cuatro devueltas, seis disponibles, CxP original de COP 90.000 con
saldo de COP 54.000, asiento balanceado y gasto asociado intacto en COP 5.000.
La última ejecución duró 1,3 minutos; no es una medición de latencia del motor.

Auditoría posterior de este incremento, 2026-10-24: se revisaron store, handler,
servicio, contratos consumidos, página, hook y pruebas. La aceptación conserva
hash, bloqueo serializable, alcance y replay; numeración y secuencia reutilizan
el allocator existente. El ledger recibe un solo lote ordenado, sin consultas
por partida ni otra fórmula de valoración. Saldos financieros y asiento siguen
en el único processor contable; la revisión corrigió arriba la descripción
antigua que atribuía esos saldos al handler documental. No se creó tabla, motor,
cola, catálogo, estado ni reintento adicional. La captura se reinicia al cambiar
de tenant/sede y sus consultas se identifican con ese mismo contexto; el listado
tiene un propietario y refresco tras aceptación para leer el procesamiento
asíncrono, sin polling. Los campos y el cierre se bloquean durante el envío.
La prueba de rollback conserva el error SQL original y demuestra aceptación
posterior única. El cambio de lote no exige esquema nuevo y su reversión usa
las mismas tablas; no hay backfill ni reproceso histórico. Pasaron las 872 pruebas
Foundation, build de API Release, build web y lint (cero errores, nueve avisos
preexistentes). Evidencia local: `auraly-purchase-return-batch-audit-green`,
`auraly-purchase-return-foundation`, `auraly-purchase-return-real-browser` y
`auraly-purchase-return-scope-build` en TEMP. Esto cierra este incremento;
la trazabilidad FIFO y los cargos posteriores continúan pendientes.
