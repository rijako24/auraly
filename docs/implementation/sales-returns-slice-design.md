# Rebanada conectada de devoluciones de venta

Fecha: 2026-08-03

## Preparación de trazabilidad de costos — 2026-10-24, verificada en local

El cargo posterior aprobado en compras requiere conservar el origen también al
devolver una venta. Antes de incorporar esa atribución al ledger, el handler
existente debe enviar sus partidas vendibles ordenadas al `PostBatchAsync` del
mismo `SqlInventoryLedgerWriter`. No cambia la política `WeightedAverageReceipt`,
el costo histórico, la disposición física, el reembolso ni el snapshot fiscal.
La aceptación ya carga y guarda líneas/cargos por conjunto. La numeración y la
secuencia deben compartir el allocator existente, conservando el rechazo de una
serie ausente o agotada; no se aprovisiona una serie desde esta captura.

Presupuesto de este paso: hasta 500 partidas por el contrato existente, una
lectura y una escritura de ledger por devolución, sin I/O por partida; comparar
una y veinte partidas con el mismo total y verificar que los comandos no crezcan.
La medición del procesamiento documental debe permanecer bajo dos segundos, sin
diagnósticos concurrentes. Se deben conservar cuadre, valor, cantidades, nota
crédito, reembolso único y replay sin efectos. Este paso no crea asignaciones
FIFO, tablas, procesos o estados nuevos, ni modifica vistas o impresión.

La regresión primero reprodujo 56/113 comandos para una/veinte partidas. El
handler y la proyección de líneas de Reporting dejaron el I/O por partida: la
primera repetición hizo 55/55 y la suite ampliada 56/56; la configuración de cada
fixture agrega el mismo comando a ambos tamaños. El procesamiento documental
midió 61,2/60,3 ms en la primera y 28,7/32,3 ms en la segunda, bajo el gate de dos
segundos. Son muestras locales, no un p95 productivo. Se comprueban la cantidad
física, valoración final, evidencia del pool, reembolso único de COP 5.950,
snapshot de nota crédito y coincidencia de las líneas de Reporting con las
partidas operativas, incluidos signos, costo, disposición y motivo. Un replay
no inserta kardex ni hechos. Un replay ya `Processed` tampoco publica otra señal;
uno pendiente conserva la activación del trabajo existente. Tres casos de
aplicación prueban esos estados; el terminado falló antes del guard.

El fallo inyectado en el último de veinte hechos del ledger viola el CHECK
original después de preparar los balances. La transacción completa se revierte:
cantidad/valor intactos, sin kardex, snapshot fiscal, fuente contable, reembolso
ni trabajo de Reporting. La aceptación queda pendiente y el mismo worker la
procesa una vez al llegar su fecha de retry; la siguiente entrega es inerte.
No se escriben estados, cursores ni fechas de retry por SQL para recuperar.

Pasaron 11 casos iniciales y 55 en la regresión ampliada de devoluciones de venta
y compra, recepciones, ledger y Reporting, incluido ese fallo. Pasaron las 875
pruebas Foundation y las compilaciones backend/integración; siguen los cuatro
avisos NuGet preexistentes de la dependencia fiscal. Evidencia local en TEMP:
`auraly-sales-return-batch-red`, `auraly-sales-return-batch-green`,
`auraly-sales-return-batch-audit-green`, `auraly-sales-return-signal-red` y
`auraly-sales-return-foundation`, con sus TRX/logs. No hubo cambio de frontend en
este incremento; la regresión SQL de devolución conserva la impresión por los
renderers existentes. La regresión visual integral sigue siendo un gate global.

Auditoría posterior: revisados handler, store, servicio, writer de Reporting,
pruebas y sus consumidores. Inventario, finanzas, fiscal y Reporting conservan
sus motores, transacciones y tablas. El lote mantiene el orden de valoración y
la disposición `NotReturned` sin movimiento físico; costo y redondeo siguen en
sus propietarios. La aceptación conserva hash, scopes/permisos, bloqueo y clave
de idempotencia. Solo delega número/secuencia al allocator existente y traduce
sus errores conservando la causa; la compuerta arquitectónica cubre esta ruta.
No hay lecturas ni escrituras por partida añadidas, API paralela, catálogo,
abstracción, estado, job, reintento o proceso de recuperación nuevo. El cambio es
compatible con los payloads/tablas anteriores, no exige migración ni backfill y
puede revertirse sin modificar documentos aceptados. El diff pasó su comprobación
de espacios. Esto cierra este incremento; FIFO, cargos posteriores y la auditoría
completa del diseño contable permanecen pendientes, sin despliegue.

## Diagnóstico

Auraly ya confirma una devolución como documento durable. El motor operacional
procesa exactamente una vez sus líneas e inventario vendible y publica señales
durables; los motores contable y fiscal canónicos procesan respectivamente el
resumen económico/asiento y la nota crédito. No se crea un segundo motor ni una
venta negativa.

La rebanada pendiente debe conectar esa base con consultas y experiencia operativa, y cerrar dos efectos económicos que hoy están incompletos: la aplicación a una cuenta por cobrar y el registro de un reembolso de efectivo dentro de la sesión de trabajo.

## Alcance de esta rebanada

- búsqueda paginada de facturas retornables por número Auraly, número fiscal, CUFE, cliente y producto;
- detalle basado en la factura original, incluyendo cantidades ya devueltas y saldo por línea;
- devolución parcial o total, con cantidades decimales;
- motivo, observación y disposición física por línea;
- consulta paginada e historial de devoluciones;
- confirmación desde la vista web;
- acceso desde facturación online reutilizando el mismo editor;
- reembolso en efectivo por el valor confirmado de la devolución, aunque la venta se haya pagado con otro medio; si el POS aporta una sesión de trabajo abierta, el movimiento queda asociado a esa caja;
- aplicación primero a la cuenta por cobrar originada por la factura y creación de saldo a favor solamente por el excedente;
- inventario, contabilidad y nota crédito mediante los motores canónicos existentes y sus señales de outbox;
- `sales.returns.create` como único permiso operativo para buscar la factura y confirmar la devolución, sin depender del usuario o sesión que emitieron la venta;
- aislamiento por negocio, idempotencia y concurrencia con SQL Server real.

## Reglas económicas

`CustomerCredit` no significa crear siempre un saldo a favor. El motor contable
aplica el valor en este orden:

1. reduce el saldo abierto de la cuenta por cobrar de la factura original;
2. registra un movimiento compensatorio inmutable en el libro CxC;
3. si queda un excedente, crea el saldo a favor del cliente.

El reembolso no puede superar el valor retornable de la venta; en efectivo no
exige que el pago original haya sido en efectivo. Desde POS incluye la sesión abierta del usuario para
afectar su cierre; desde administración puede omitirse y se registra como
liquidación de tesorería/contabilidad, sin inventar un movimiento de caja.

El importe de una devolución incluye la parte del ajuste al peso cobrado en la
factura original. El documento operacional asigna ese ajuste proporcionalmente
al valor acumulado de líneas y cargos devueltos, con cuatro decimales; la última
devolución recibe el remanente exacto. El detalle consultado muestra el ajuste
pendiente para anticipar el importe. Los motores contable y fiscal consumen el
importe ya confirmado; ninguno vuelve a decidirlo.

## Destino físico

- `Sellable`: retorna a inventario vendible en la bodega receptora.
- `NotReturned`: no crea entrada física.
- `Inspection` y `Damaged`: permanecen bloqueados en la interfaz hasta existir una bodega o estado de inventario canónico para cuarentena y averías. No se aceptan silenciosamente sin movimiento.

Esto evita la pérdida contable que produciría marcar un artículo como recibido sin representar dónde quedó.

## Límites explícitos

La primera conexión POS de esta rebanada es online. El navegador web llega mediante
su sesión HttpOnly; una caja enrolada llega a la misma API y a los mismos servicios
canónicos a través del transporte autenticado de Edge. Edge no persiste ni decide
la devolución: sin conexión al servidor, la operación se rechaza explícitamente.

La devolución offline en POS Edge requiere persistencia local del documento,
historial sincronizado de devoluciones, resolución de conflictos y outbox propia;
se construirá como rebanada separada y no se simula llamando al servidor.

Los reversos reales a tarjeta, intereses, cambios de mercancía y devoluciones sin factura original quedan fuera de este corte.

## Ampliación de diseño: historial y reimpresión (2026-09-30)

Estado: implementado localmente; validación y limitaciones del corte al final.
Se conserva una única `SalesReturnWorkspace`, compartida por la entrada del menú
y la ventana del POS. Ambos accesos muestran primero el historial:

- **Nueva devolución:** abre un modal con el tipo preseleccionado
  **Devolución de productos**, permite elegir una factura o un comprobante y
  carga el editor en ese mismo modal. Al cambiar a **Nota crédito por valor**,
  el selector espera una búsqueda de documento o un cliente y oculta las
  disponibilidades de productos. Se conserva el vínculo con la venta de origen.
- **Devoluciones realizadas:** consulta devoluciones ya confirmadas, ofrece **Ver detalle** y **Reimprimir** con icono de impresora en cada fila. Imprimir no exige abrir el detalle. No abre el editor de
  creación ni vuelve a confirmar una devolución existente.

### Búsqueda y detalle

El historial y el selector conservan sus filtros por separado. La lista de
orígenes se consulta al abrir el modal y su detalle al elegir un documento.
Cada consulta tiene un único propietario.

| Filtro | Nueva devolución | Devoluciones realizadas |
| --- | --- | --- |
| Buscar | Factura/comprobante original, número fiscal, CUFE o producto según búsqueda existente | Número de devolución o número interno del documento original |
| Cliente | Combo canónico de terceros por `CustomerId` | Mismo combo, filtro por `CustomerId` |
| Desde / hasta | Fecha de la venta | Fecha de la devolución |
| Solo con productos disponibles | Aplica a devolución de productos | No aplica |
| Estado | Se conserva el comportamiento actual | Se muestra el estado operativo y fiscal; el contrato conserva el filtro operativo, sin agregar otro selector local |

Presupuesto local: página de 25 filas en menos de 2 segundos con 1.000 devoluciones; una solicitud HTTP y un comando SQL para página/conteo, dos comandos para detalle y cero lecturas de datos al renderizar. Medir sin builds/suites concurrentes.

El historial muestra número de devolución, documento original, cliente, fecha,
importe devuelto y estados operativo y fiscal separados; el detalle incluye la resolución económica.
La búsqueda existente del historial no cubre CUFE, producto ni número fiscal;
no se anuncia esa cobertura en el campo. La página inicial contiene 25 filas,
con límite de servidor de 100 y total de resultados fiable incluso cuando una
página queda vacía. Aplicar filtros reinicia la página de esa pestaña.

El detalle presenta líneas y cantidades devueltas, motivo, observaciones,
resolución económica, importes, cargos y ajuste al peso cuando existan. Se
reutiliza el documento aceptado; no se recalcula con precios, impuestos o datos
comerciales actuales. El estado fiscal se presenta con su estado real, sin
mostrar una devolución pendiente como nota crédito fiscal validada.

### Impresión heredada de facturas

**Reimprimir** usa la configuración vigente de salida de facturas de la misma
sede/caja y su transporte actual: tirilla de 58/80 mm, media hoja u otro formato
ya soportado. Reutiliza selección de impresora y preparación de marca; no agrega
configuración independiente de devoluciones. En navegador conserva la salida
de navegador; en POS instalado utiliza el transporte de impresión existente.

El contenido identifica la devolución y su documento original. El formato físico
se toma de la configuración actual, pero los importes y datos históricos salen
del snapshot aceptado. Esta acción imprime una copia operacional de la devolución,
con su estado fiscal; no sustituye la representación de la nota crédito electrónica
del artefacto fiscal canónico. La plantilla `sales-return` v1 es independiente de
las versiones publicadas de factura. Los documentos nuevos guardan la versión en
el payload durable; los anteriores sin esa propiedad se representan con v1.

Reimprimir es lectura y salida a impresora: no repite inventario, reembolso,
contabilidad, envío fiscal ni apertura del cajón. Si falla la impresión, informa
el fallo y permite volver a imprimir el mismo documento sin reconfirmarlo.
La disponibilidad de logo/impresora nunca bloquea la confirmación operacional;
se aplica la frontera de marca de las invariantes arquitectónicas.

### Implementación y propietarios

- `SalesReturnQueryService` y `SqlSalesReturnQueryStore` ya ofrecen historial
  paginado y detalle. Se extienden esos contratos; no se crea otra tabla, cola,
  motor ni copia de devoluciones para esta pantalla.
- El frontend y los adaptadores API/Edge conectan historial/detalle al mismo
  propietario de consultas; el transporte de Edge no crea otra proyección local.
  El detalle de la venta de origen lee encabezado, pagos, líneas y cargos en
  un solo comando SQL con resultados separados. El encabezado aplica el
  alcance de empresa y sede antes de ejecutar las demás lecturas.
- El historial exige el permiso existente de lectura; no se concede por tener
  permiso de creación. El alcance autorizado debe resolver tenant y negocio
  seleccionado de manera consistente también en POS, sin inventar una sesión
  de caja abierta para consultar o reimprimir.
- El detalle incorpora líneas, cargos y ajuste al peso del documento aceptado,
  y la identidad histórica del cliente de la venta original. `SalesReturnReceipt`
  adapta esos importes al contrato compartido de impresión sin volver a calcularlos.
- Los renderers existentes de tirilla HTML, ESC/POS y hoja reconocen la copia
  operacional versionada mediante `SalesReturnPrintDetails`. La representación
  fiscal existente mediante `CreditNotePrintDetails` mantiene su recorrido.

### Evidencia exigida para la implementación

1. Misma vista y comportamiento desde menú, POS web y POS instalado online;
   cambio de pestaña sin consultas de vistas ocultas ni pérdida de filtros.
2. Historial paginado: una solicitud por carga/filtro explícito, consulta SQL
   por conjunto con cantidad acotada de viajes, sin cargar todo ni I/O por fila.
   Detalle e impresión con lecturas acotadas independientes del número de líneas;
   medir viajes y latencia con datos representativos antes de entregar.
3. Verificar tirilla de ambos anchos y media hoja, devoluciones parciales y
   completas, cargos/ajuste al peso y estado fiscal pendiente/validado. Comparar
   datos y totales contra el documento aceptado; conservar las plantillas viejas.
4. Probar aislamiento por tenant/negocio y permiso de lectura en ambos
   transportes. Un identificador ajeno falla también en detalle e impresión.
5. Reimprimir repetidamente y tras fallo de impresora produce cero escrituras
   operacionales/financieras/fiscales y cero aperturas del cajón. Probar además
   que confirmar conserva sus efectos una sola vez, independientemente de imprimir.

No se incorpora historial offline ni una nueva política de sincronización en
esta ampliación. La revisión del precio/descuento del producto genérico es un
recorrido independiente de ventas y reporting, no una regla de devoluciones.

### Evidencia de integración y auditoría del corte

La suite enfocada de SQL real pasó 8 casos el 2026-09-30, incluidas dos
devoluciones parciales con ajuste al peso positivo/negativo, permiso de lectura,
rechazo de negocio distinto al contexto autorizado, total de una página vacía,
filtros de cliente y cuenta, y compatibilidad de opciones compactas de Gastos.
`Two_partial_returns_reverse_the_exact_rounded_sale_total` instrumenta SqlClient:
una página de 25 entre 1.000 devoluciones tomó 97,8 ms, con un comando para
listado/conteo y dos para detalle. Medición local aislada; no es un p95 productivo.

Auditoría: se reutilizan Returns, Accounting, Parties y los transportes/renderers
de impresión existentes. No se agregan tablas, jobs, workers, escrituras financieras
ni polling. El payload de devolución incorpora solamente la versión de su nueva
copia; la clave/hash de confirmación y el writer operacional no cambian. Las
consultas aplican tenant/negocio y permisos; la API web rechaza que el parámetro
de negocio sustituya el contexto ya autorizado. API/Edge conservan autenticación
e identidad del usuario. El listado carga solo con su pestaña activa y cada acción
de detalle/impresión tiene un propietario; renderizar no consulta datos ni marca.

La ampliación de contratos es aditiva y no requiere migración SQL. El frontend
nuevo requiere desplegar primero sus API/Edge compatibles; revertir la UI no borra
datos ni revierte devoluciones aceptadas. No se hizo despliegue. Las impresiones
se validan con renderers y transportes simulados; no se certifica una impresora física.

Regresiones ejecutadas: 61 pruebas Foundation de cálculo/mapeo/renderers, 14 del
host Edge y 5 E2E de navegador (cuentas, tirilla/media hoja, instalada online y
caja preparada), además de los 8 casos SQL. La consulta independiente no prepara
la marca al entrar: la valida solo al reimprimir. La caja preparada usa su copia
local y la devolución incrustada reutiliza la preparación propietaria del POS.
Un fallo de preparación se informa al imprimir y permite usar el nombre disponible.
Se retiró el mapeo duplicado de recibos en el host para conservar referencia,
estado, ajuste al peso y metadata a través del mapeo compartido.

## Despacho antes del recaudo — ampliación del 18 de noviembre

La decisión de recaudo/cierre único del documento propietario de Despachos añade
`ReverseUncollected` al mismo contrato de devolución. No es una opción general
del editor ni un reembolso: exige permiso de conciliación, despacho en proceso,
solicitud del administrativo de esa operación, venta atribuida al despacho y
coincidencia exacta con la mercancía declarada. Una venta ya recaudada no puede
utilizar esa resolución. El replay conserva su recibo original y no revalida la
configuración ni repite efectos.

Las devoluciones internas que aplican únicamente al crédito también conservan
`DispatchId` con la resolución existente `CustomerCredit`. El vínculo exige el
mismo permiso y valida la operación aceptada, el solicitante y las cantidades
de entrega; no convierte esa resolución en una devolución pública sin controles.
Permite devolver completamente una venta a crédito sin producir dinero recibido.
El replay usa el mismo comando aceptado, incluido ese vínculo.

La aceptación conserva las porciones de los pagos lógicos originales cancelados,
reservando también las devoluciones aceptadas aún sin contabilizar. Su asignación
por número de pago es determinista; no pretende distribuir dinero recibido por
factura. El motor documental y el ledger siguen siendo los únicos escritores de
la devolución física. El processor financiero existente conserva las partidas de
liquidación en SalesReturnSettlements y revierte los auxiliares realmente usados
por la venta, leídos mediante accounting.SalePaymentPostingFacts. No crea dinero
de caja, CxC ni saldo a favor. En una venta mixta aplica primero a la deuda
existente, conservando ReceivableReversalAmount; sólo el remanente cancela pagos
lógicos. Esa porción de deuda queda reservada en ObligationAvailability desde
la aceptación, excluyendo el propio retorno al aplicar su efecto. Reporting
conserva la devolución comercial y sólo el CreditApplication real; no inventa
un Refund ni una aplicación por la parte nunca recaudada. La nota fiscal y la impresión siguen
sus contratos existentes, sin editar plantillas publicadas ni reenviar la venta.

La captura del despacho consume la frontera pública `SalesReturnValuation` de
Returns.Application; esta delega en el único `SalesReturnAmountCalculator` del
dominio de devoluciones y devuelve importes, sin exponer sus modelos internos ni
referenciar Domain.Returns desde otro módulo. No agrega consultas ni otro motor.
La asignación de despacho y la aceptación de devolución bloquean la misma clave
de `PK_SalesDocuments` antes de tomar su fotografía. Un índice secundario de
cobertura no sirve como cerrojo común: sus bloqueos de clave son independientes.
La búsqueda forzada por `DocumentId` limita ese bloqueo al lote seleccionado,
sin recorrer otras ventas. El rechazo por cantidad excesiva se presenta en español.
La valoración conserva cuatro
decimales y el ajuste de pago acumulado. El evento aceptado conserva ReturnTotal;
el cierre no repite otra fórmula. Una entrega fallida devuelve todos los cargos
por el contrato canónico. La devolución financiera vuelve a comprobar el importe
aceptado y falla si otra operación alteró el saldo retornable. Los datos anteriores
conservan su valoración durante el cutover versionado; no hay fórmula histórica
condicional en runtime.

Evidencia inicial: dispatch-uncollected-vertical.trx, nueve casos aprobados de
venta/pedido/despacho/conciliación. Incluye devolución parcial de comprobante y FE,
entrega fallida, mismos/distintos auxiliares, cuatro medios y configuración inválida
seguida de reintento. La regresión dispatch-uncollected-regression.trx aprueba 33
casos, incluidos permisos, replay, errores de inventario, devolución/redondeo
existente, cierre normal y ALTER/backfill desde las tablas comunes anteriores.
La ampliación de crédito tiene 14 escenarios de negocio aprobados en
 dispatch-partial-credit.trx; el decimoquinto falló por el texto esperado de un
mensaje, conservado y vuelto a verificar en dispatch-credit-reservations.trx.
return-reservation-audit.trx prueba además el rechazo de un pago que consumía
una devolución pendiente, aplicación posterior y replay sin repetir efectos.
Los fallos iniciales de preparación de esa prueba se conservan en sus logs.
`dispatch-collected-refund.trx` aprueba 17 escenarios y comprueba también ese
CreditApplication. El reembolso posterior por tarjeta usa OriginalDispatchPaymentId:
identifica el recaudo real, su franquicia/aprobación y el auxiliar congelado en el
resultado de contabilización del cierre. El número del pago original continúa
identificando sólo pagos de ventas recaudadas en sesión normal. No se admite
reembolsar por ese número un pago lógico de pedido. La reserva incluye devoluciones
aceptadas; dos reembolsos concurrentes no pueden gastar dos veces la disponibilidad.
La prueba cambia efectivo lógico por tarjeta real y acredita exactamente ese
auxiliar, conserva el asiento de venta y agota el presupuesto con dos devoluciones.
No consulta el catálogo actual para inventar la cuenta histórica del reembolso.
La consulta retornable y el editor reutilizan el mismo contrato con un identificador
opcional; los documentos antiguos no cambian de identidad ni de hash.
Esto no acredita todavía todo el release y no se ha desplegado este incremento.

### Recaudo corregido en cierre normal (18 de noviembre de 2026)

El editor y la aceptación consultan `accounting.SaleRefundAvailability`. El
límite común a todos los medios de reembolso usa cobros comprobados, incluidas
conciliaciones contabilizadas y dinero aplicado a la cuenta por cobrar. Cuando
una aplicación mezcla dinero y conceptos sin tesorería entre varios documentos,
el límite solo considera el dinero demostrable para esa factura. El cálculo
resta también los reembolsos aceptados y aún en procesamiento; el límite de
cada transacción de tarjeta sigue aplicando.

La devolución conserva el valor comercial y fiscal original. La liquidación
revierte la parte proporcional de las retenciones con el auxiliar histórico y
usa el neto para el reembolso o abono a cartera.

La venta y su XML permanecen inmutables. Para una devolución posterior al cierre,
la consulta y el processor usan los campos efectivos de
`accounting.SalePaymentPostingFacts`: medio, importe, franquicia, aprobación y
auxiliar realmente aplicado por la conciliación. Los campos originales siguen
siendo la evidencia de origen para otras reversiones. No se obtiene el datáfono
original o corregido desde la configuración actual al reembolsar.

La aceptación reserva la tarjeta desde el encabezado `SalesReturns`, incluida
una devolución todavía sin settlements. No se puede reembolsar mientras la
corrección no haya terminado, ni corregir nuevamente un recaudo con reembolsos
aceptados. La venta original conserva el bloqueo común para ambas aceptaciones.
No se añaden tablas, estados, jobs ni otro motor financiero.

El modo comercial sin contabilidad conserva su contrato, con y sin forma nativa:
no exige un asiento de origen que nunca existió ni fabrica una reclasificación.
Cuando se requiere asiento, el auxiliar histórico sigue siendo obligatorio. La
fuente aceptada y los movimientos anteriores no se reparan ni se recalculan.

La captura vigente de `CustomerCredit` exige deuda suficiente de la factura;
esto sustituye la propuesta anterior de crear automáticamente un saldo a favor
por cualquier excedente. Las fuentes ya aceptadas conservan su snapshot. Una
venta histórica ya cobrada no puede resolverse suponiendo un nuevo reembolso:
ese caso del despacho sigue siendo una compuerta de diseño explícita.

Verificación focalizada: `closure-effective-refund-final.trx` (11 aprobados),
`effective-tender-return-regression-final.trx` (19 aprobados) y
`native-commercial-final.trx` (8 aprobados; incluye revalidaciones de los casos
afectados, no ocho casos adicionales independientes). Incluyen cambio entre
datáfonos, efectivo a tarjeta, cambio posterior de configuración, reserva antes
del procesamiento, replay, modo comercial y devoluciones canónicas. La consulta
del detalle conserva cuatro comandos SQL. Se conservan las ejecuciones fallidas
que identificaron los problemas y las posteriores que los corrigen. El detalle
de aceptación, despliegue y rollback está en `cash-session-and-count-design.md`.

### Nota por valor y devolución con cobro parcial

El formulario de devoluciones usa la venta de origen para ambos tipos y muestra
un único campo de centro de costo. En el panel, un centro de origen activo se
envía al comando existente de apertura o reanudación de sesión. Si el origen
carece de un centro activo, el mismo campo permite elegirlo para la sesión.
En POS se usa la sesión que ya está abierta y se muestra el centro de origen.
La nota
por valor distribuye el importe entre los saldos de las líneas, con sus bases e
impuestos originales. La cantidad y el costo reconocidos en inventario son
cero. Una devolución de productos posterior conserva la cantidad original
disponible y calcula su importe sobre el saldo después de los descuentos. Para
una factura electrónica, se conserva su referencia fiscal y se emite la nota
con concepto 3. Un comprobante de venta genera un documento interno.

La aceptación recibe el saldo de cartera que vio el usuario. Con el bloqueo de
la venta, valida ese saldo y reserva la parte del neto que cubre la deuda. Si
hay un excedente, el medio elegido reembolsa únicamente ese excedente y se
valida contra `accounting.SaleRefundAvailability` y el recaudo individual si
es tarjeta. Los anticipos o cruces sin tesorería quedan fuera del importe
reembolsable. Si el saldo cambió, el usuario consulta de nuevo antes de
confirmar. Las aplicaciones y el reembolso se procesan en la transacción
existente. El cierre y los reportes de medios de pago registran solo la
salida efectiva. Un reintento devuelve los importes ya aceptados.

Los informes de cartera conservan `Original − pagos − saldo` en **Notas y
ajustes**. Para clientes, las aplicaciones de notas se leen al corte desde
`SalesReturnReceivableApplications`. Para proveedores se reutiliza la parte
aplicada de `PurchaseReturnFinancialEffects`; el excedente se muestra como
saldo a favor. Si otro ajuste compensa el importe de la nota, la vista y la
impresión desglosan el valor aplicado y la exportación lo incluye por separado.
