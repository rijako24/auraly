# Decisión: sesiones operativas y cierre por usuario

Fecha: 2026-07-31  
Estado: obligatoria  
Prevalencia: reemplaza la sección de efectivo y arqueo de `decision-eliminar-caja-contexto-usuario-dispositivo.md` y cualquier diseño basado en cierre, entrega o arqueo de caja.

## Decisión

Auraly no modela arqueo, entrega ni cierre de caja. La unidad de responsabilidad operativa y financiera es `WorkSession`.

Una sesión se abre con:

- `WorkSessionId`;
- `TenantId`;
- `BusinessId`;
- `WarehouseId` solo en documentos; es nullable e histórico en `WorkSessions`;
- `UserId`;
- `DeviceId` opcional;
- fecha y hora de apertura;
- estado.

Ventas, pagos, devoluciones, anulaciones y movimientos de efectivo conservan el `WorkSessionId` que los originó.

## Cierre

Al cerrar la sesión operativa se genera un cierre por usuario con:

- ventas y devoluciones;
- totales por medio de pago;
- ventas, abonos a cartera y pagos a proveedores guardan la transferencia con
  el mismo código `Transfer`; el cierre agrega esos movimientos en un solo medio;
- el corte de datos normaliza los abonos, pagos, movimientos y cierres anteriores
  a `Transfer` antes de publicar el código nuevo. Conserva el cierre original en
  auditoría y su fuente contable inmutable. Si ya se contabilizó una diferencia
  falsa, exige primero un comprobante manual correctivo contabilizado. Después
  del corte no hay una ruta de compatibilidad para `BankTransfer`;
- efectivo esperado y contado cuando corresponda;
- diferencias;
- anulaciones y reimpresiones relevantes;
- fecha, sede, usuario y dispositivo opcional; las bodegas quedan en el detalle de
  los documentos, no como propietarias del cierre.

La vista previa y la confirmación usan la misma lectura del turno en
`SqlWorkSessionStore`. El lote delimita las ventas por usuario, tenant, empresa
y turno antes de abrir el JSON de sus pagos. Calcula una vez los importes por
medio e incluye los del catálogo activo y los movimientos históricos sin
opción activa. La lectura de cargos reutiliza el alcance y evita transportar
los snapshots con arrays de cargos vacíos. El lote conserva las fuentes, el
orden, las reglas de redondeo y los dos comandos SQL de la vista previa.
En el mismo lote se resuelven los orígenes de los abonos y pagos del turno con
la vista `accounting.PortfolioPaymentOrigins` antes de consultar sus partidas
aplicadas. Así se conserva el número del recibo o comprobante padre, con una
consulta por conjunto y sin expandir la vista en el detalle de cada aplicación.

Si una diferencia de efectivo se carga como cuenta por cobrar al empleado, el
usuario dueño de la sesión debe tener un tercero y un empleado activo en el
**mismo tenant** del cierre. Una ficha de empleado de otro tenant no habilita el
cargo, aunque el identificador del usuario coincida.

El cierre puede imprimir una tirilla denominada **Cierre de sesión**. Nunca se muestra “cierre de caja”.

El rango de fechas del listado central se interpreta en el calendario de cada
sede, con inicio inclusivo y fin exclusivo del día siguiente según su
`Businesses.TimeZone`. No usa medianoche UTC ni un desplazamiento fijo. El
listado por tenant carga las zonas una vez por conjunto mediante
`SqlBusinessLocalDates` y usa los mismos límites en conteo y página antes de
enriquecer su detalle. La lectura adicional de configuración es necesaria para
esa autoridad de calendario; no es un refetch del listado. La primera página
con datos conserva cuatro comandos SQL en total, independientemente del número
de cierres; una página vacía conserva tres. No se modifican instantes del cierre,
snapshots históricos, pagos, asientos ni reglas de conciliación por esta consulta.

La regresión de navegador del 25 de octubre detectó el corte incorrecto después
de las 19:00 de Colombia: un cierre local del día quedaba fuera por pertenecer
al siguiente día UTC. Los casos aislados de Bogotá, Berlín, límites de día y
cambio de horario reprodujeron cinco fallos con el lector anterior. La prueba
visual identifica el cierre recién creado por su instante, en vez de abrir el
primer cierre histórico disponible. Los seis casos nuevos pasan, incluido el
conteo y la página en dos zonas distintas, con cuatro comandos en una página
con datos y tres en una vacía. API/infraestructura/tests compilan y el test de
navegador pasa lint. La corrida ampliada de sesiones aprobó 36/37 casos;
el lector de 10.000 cargos agotó su espera y la instancia registró 104 segundos
acumulados en `RESOURCE_SEMAPHORE`. Después de liberar memoria de la interfaz
propia, su repetición aislada aprobó los dos volúmenes, con p95 de 1.366,4 ms
para 10.000 cargos, veinte muestras y los mismos dos comandos. No se cambió esa
consulta, su timeout ni el gate de dos segundos. Se conservan la corrida fallida
`auraly-closure-local-dates-green.trx` y la repetición
`auraly-closure-charges-isolated-repeat.trx` como evidencias separadas. La
repetición visual bancaria pasó después (44,4 segundos): publica el egreso,
cierra la sesión, encuentra ese cierre en su fecha local, verifica la partida
bancaria y valida su corrección de referencia desde el mismo diálogo. Los otros
ocho recorridos reales de contabilidad, gastos, compras, cartera, pedidos y POS
habían pasado en la corrida anterior de nueve; esa corrida se conserva como
8/9 y la repetición como 1/1, no como una corrida completa verde inventada.
Evidencia: `auraly-warehouse-correction-real-ui.log` y
`auraly-closure-local-dates-real-ui.log`. API y web se dejan en local, sin
despliegue remoto. La auditoría de este arreglo comprobó el helper de fechas,
los dos filtros SQL, permisos/tenant, comandos acotados, paginación anterior al
enriquecimiento y ausencia de escritores, estados o cargas frontend adicionales.

La vista central de cierres consulta esa misma sesión canónica. Si está abierta,
muestra sede, usuario, apertura y duración, y abre el mismo diálogo de conteo y
cierre utilizado por el POS. Cerrar desde esa vista no cierra la autenticación: el
próximo flujo que maneje dinero abre o recupera una nueva sesión según estas reglas.
Si no existe una sesión abierta, la vista informa **Caja cerrada** y puede mostrar el
último cierre como referencia, sin fabricar una sesión.

El contador de denominaciones es una ayuda de captura y puede imprimir una tirilla
independiente con empresa, sede, usuario, fecha, cantidad y subtotal por denominación
y total contado. Imprimir el conteo no abre, cierra ni modifica la sesión.

El siguiente usuario abre una nueva sesión en el mismo equipo. Si la aplicación se interrumpe, la sesión abierta se recupera y no se reemplaza silenciosamente.

Si la sesión conserva ventas pausadas, el cierre exige el permiso ordinario
`work-sessions.close-with-paused-sales`. Un usuario que solo tenga
`work-sessions.close` debe obtener autorización POS antes de abrir el conteo y antes
de cerrar. El servidor vuelve a comprobar las ventas pausadas dentro de la transacción
de cierre para cubrir carreras; el rol Cajero no recibe este permiso por defecto y el
rol Administrador sí lo recibe siempre.

Cada usuario mantiene una sesión web abierta y puede mantener una sesión local por
equipo enrolado. Pestañas y navegadores web recuperan el mismo `WorkSessionId` web;
un Edge recupera únicamente el suyo. Cambiar la autenticación activa no abre ni
cierra trabajo. Una nueva sesión del mismo canal/dispositivo solo puede comenzar
después del cierre operativo explícito de la anterior.

En la caja preparada, el abono, pago a proveedor o reintegro de una devolución
solo entra al cierre local después de la aceptación del servidor. La proyección
local se termina aunque el navegador cierre su petición justo después de esa
aceptación; una respuesta inválida se deja identificada para reintentar con la
misma clave, sin dar por aceptado un movimiento que no confirmó el servidor.

## Eliminación

Se eliminan del modelo canónico:

- `CashSession`;
- `CashierShift`;
- `CashCount` y sus cursores;
- entrega de cajero;
- cierre de caja;
- arqueo de caja;
- permisos, rutas y textos asociados a una caja.

La conciliación de efectivo se conserva como parte del cierre de sesión del usuario.

La conciliación posterior reutiliza el mismo `WorkSessionClosure` y su snapshot
inmutable. El efectivo se verifica como un total contado. Tarjeta y transferencia se
verifican comprobante por comprobante desde los pagos y movimientos que
ya pertenecen a la sesión; cada uno queda marcado como verificado o no encontrado. El
detalle de ventas y devoluciones en efectivo es informativo; en tarjeta y transferencia
cada factura, comprobante y devolución exige verificación individual.
Los abonos, pagos a proveedores, entradas y salidas en efectivo sí conservan la
verificación individual. El esperado de efectivo usado al conciliar es el mismo
`ExpectedCash` persistido al cerrar la sesión, incluida su base inicial; no se
compara el conteo físico con el neto aislado de los movimientos de efectivo. El
servidor vuelve a obtener esas fuentes dentro de la transacción, exige una decisión
exactamente una vez por comprobante y calcula el valor verificado de los medios no
efectivos; el efectivo se toma del conteo físico confirmado. El cliente no puede omitir
comprobantes ni cambiar los importes de los documentos mediante el conteo. Un
faltante y un sobrante entre medios se resuelven corrigiendo el comprobante
concreto que se registró con el medio equivocado; la vista no ofrece un cruce
global sin identificar el documento.
La confirmación coteja las claves y suma los importes en SQL en un solo viaje; no
materializa todas las filas de la sesión en memoria del servidor.
Las devoluciones y salidas conservan su signo en medios distintos de efectivo;
su neto verificado puede ser negativo. El efectivo físico contado permanece no negativo.
Las devoluciones se seleccionan por su `WorkSessionId` y `BusinessId`, igual que
los totales del cierre. Usuario y rango horario no sustituyen esa identidad:
un usuario puede tener sesiones simultáneas y registrar una devolución con fecha
anterior. La consulta no atribuye devoluciones históricas sin sesión por inferencia.

## Correcciones durante la conciliación

El diálogo existente conserva **Verificado** y **No encontrado** por comprobante.
**Corregir** es una tercera acción, no un tercer estado de verificación: abre una
ventana breve con el documento original, medio e importe registrados, y permite
indicar el medio y el importe realmente recibido o entregado, con motivo obligatorio.
La fila muestra después ambos valores y el efecto en el cuadre. No se presentan
todas las filas como campos editables. Los seis grupos de efectivo —facturas y
comprobantes, devoluciones, abonos a cartera, pagos a proveedores, entradas y salidas—
muestran cantidad y total y se expanden por separado. Al expandir, se solicitan
100 movimientos por página al servidor y el siguiente lote se carga al llegar al
final; nunca se traen todas las facturas para calcular un total visible. Los
totales y cantidades del grupo cubren toda la sesión aunque solo se haya cargado
la primera página: se agregan sobre la fuente filtrada y los nombres y documentos
se enriquecen solo después de limitar el detalle a la página. Las verificaciones
ya decididas se conservan al cargar más
páginas. El efectivo físico confirmado puede corregirse como conteo, sin cambiar
por ello el importe de un documento.

La validación previa de **Corregir** consulta únicamente las claves
de los movimientos seleccionados y los campos necesarios para validar; no
enriquece filas para presentación ni materializa toda la sesión para luego
filtrar. Las ventas con estado operativo `Completed` se reconocen como procesadas
para esta validación. La aplicación final conserva sus bloqueos y comprobaciones
transaccionales sobre el conjunto completo de la sesión.

Los cargos de facturación de un cierre se leen desde su array congelado,
mediante `IWorkSessionStore`, con filtro de medio y páginas de hasta 100 cargos.
El servidor cuenta y suma el conjunto filtrado antes de paginar; devuelve por
separado el resumen de todo el cierre para sus tarjetas por medio. La pantalla
conserva un solo propietario de página/filtro y usa 50 cargos por página. Abrir
un medio cambia esa misma selección; volver reutiliza la caché inmutable. No
descarga el snapshot completo para extraer cargos ni consulta por cada fila.
Objetivo local: dos comandos SQL por petición y p95 menor de dos segundos con
10.000 cargos, sin builds ni diagnósticos concurrentes durante la medición.

Los movimientos omitidos en el reporte de la cajera se agregan dentro de su grupo
con importe y observación obligatoria. Son evidencia de conciliación del conteo,
guardada en la instantánea inmutable; no crean otra venta, devolución, abono,
pago ni movimiento contable. Se muestra por separado el descuadre declarado al
cerrar, el importe agregado durante conciliación y la diferencia resultante. El
historial presenta la diferencia final por medio, incluidos ambos lados de una
corrección entre medios, y conserva el dato declarado original para auditoría.

Ampliación aprobada por el usuario el **2026-10-24**: tarjeta y transferencia
muestran también entradas y salidas de dinero, junto a comprobantes,
devoluciones, abonos y pagos a proveedores. Los movimientos directos de un
comprobante manual se verifican por partida de tesorería e identidad estable,
en este mismo cierre y conciliación. La fuente aceptada aporta cuenta, tercero,
medio, signo y evidencia; su proyección procesada no se vuelve a sumar.
Esto incluye aceptados pendientes de contabilizar y conserva el aislamiento de
tenant, sede, usuario y sesión web. No crea pagos, obligaciones ni otra sesión.
Cada grupo verificable indica total registrado, total revisado,
cantidad revisada y si la revisión está completa, con su sobrante o faltante.
Los totales confirmados comparten la misma presentación en móvil. Cuando lo
verificado difiere del valor reportado al cerrar, la vista señala esa diferencia
histórica como información independiente del resultado de la conciliación.

La corrección de medio distingue efectivo, tarjeta débito, tarjeta crédito y
transferencia. Las tarjetas requieren franquicia y aprobación; la transferencia
requiere referencia. Esos datos se conservan en el snapshot de auditoría y la
contabilidad usa la categoría configurada para el medio real, manteniendo el
resumen de débito y crédito en el grupo de tarjeta.

Al pulsar **Aplicar** en una corrección, el servidor valida la propuesta y las
correcciones acumuladas con las mismas reglas de fuente, saldo y contabilidad de
la confirmación, sin persistir un borrador ni ejecutar efectos. Un error se
muestra en ese diálogo. La confirmación vuelve a validar dentro de su transacción.
La vista mueve el comprobante al grupo del medio corregido, actualiza cantidades,
importes y resultado de ambos medios, y conserva visible el valor original. En
un cierre ya conciliado, el resumen agregado y las páginas usan el medio
corregido persistido en el snapshot; el documento fuente sigue inmutable.

Por compatibilidad con versiones de escritorio ya instaladas, la lectura
`/payment-verifications` conserva temporalmente su respuesta de arreglo completo.
La vista nueva usa `/payment-verifications/page`, con resumen agregado y páginas
de máximo 100 filas filtradas en SQL. La lectura anterior reúne esas páginas
internamente para conservar el contrato de clientes instalados; no se usa en
pantallas nuevas. Ambas lecturas comparten la misma consulta y autorización;
no escriben ni tienen motores distintos. Se retira la lectura
anterior cuando no haya clientes instalados que consuman ese contrato. No debe
utilizarse en pantallas nuevas por su costo para sesiones grandes.

La página enriquece únicamente las identidades seleccionadas. Las etiquetas de
venta a crédito y pagos CxP/CxC se resuelven por conjunto antes de unirlas con la
evidencia, dentro del mismo comando SQL y con una clave única por movimiento.
Los números proceden de `PortfolioPaymentOrigins` y los nombres de Parties del
tenant autorizado. No se encadenan todos los joins opcionales de los tres tipos
sobre cada fila: ese plan había estimado 156.448 filas para una sola y solicitado
19.056 KB para ordenamientos, provocando esperas de memoria de 14–30 segundos
en el navegador local. La proyección acotada elimina esos ordenamientos del
enriquecimiento; no cambia los hechos, saldos, permisos ni la conciliación.

Verificación local del 25 de octubre: 32/32 casos de sesiones y tesorería,
incluyendo el benchmark con 10.500 movimientos y páginas inicial/siguiente de
1/50 filas (p95 988,2/1.163,6/906,5 ms), siempre dos comandos. La repetición con
los filtros explícitos de tenant pasó 31/31. Las páginas de pagos nativos CxP/CxC,
con veinte muestras, dieron p95 de 166,0 a 304,8 ms. No se elevó el timeout ni
se cambió la configuración de memoria del servidor. La corrección conserva
su única consulta propietaria; las tablas temporales no son otra proyección
persistente ni un saldo editable.

La repetición del 14 de noviembre con el historial financiero acumulado
volvió a rebasar los dos segundos. El plan mostró otra ordenación de 22.440 KB
en la selección de la segunda página de 50 filas: se ordenaba `movement.*`
antes de aplicar el límite. La consulta propietaria ahora ordena únicamente
`VerificationKey` con sus criterios de orden, limita esas claves y después
recupera los hechos y la evidencia de esa página. Conserva el resumen de toda
la sesión, filtros de medio/movimiento, autorizaciones, snapshots, correcciones
y dos comandos SQL. No cambia fuentes ni escritores. La ronda acumulada
`portfolio-cold-plan.trx` aprobó las páginas 1/1, 1/50 y 2/50 con p95 de
1.930,1/1.418,7/1.648,3 ms; previews de 1/50 correcciones dieron
1.224,7/1.352,2 ms, siempre dos SQL y veinte muestras. La regresión funcional
con cartera y WorkSessionApiTests aprobó 96/96. Se conserva el fallo previo
de preview (2.442,6 ms) de `portfolio-filter-facts-final.trx`; la ronda aprobada
no lo elimina ni certifica los restantes gates del paquete de despliegue.

La regresión de cartera del 15 de noviembre reprodujo timeouts de validación
después de desaplicar pagos: tres casos fallaron en la tanda de 73, aunque
las seis variantes pasaron aisladas. El perfil conservado mostró dos sorts
en la proyección ancha de una corrección: uno estimaba 6.236 filas de 2.832
bytes para una fila real. La observación de esa misma consulta registró
`RESOURCE_SEMAPHORE`; no se atribuye la espera a una regla financiera ni se
amplía el timeout. La validación prepara ahora por conjunto las referencias
seleccionadas y los hechos de cada pago (aplicaciones y medios), con claves
únicas antes de unirlos al resto de evidencia. Sólo lee los encabezados de la
sede autorizada y conserva sus bloqueos, la transacción serializable, cuentas
originales y rechazos anteriores, incluido el conteo cero sin aplicaciones.
Preview y confirmación siguen usando `ValidatePaymentVerificationsAsync`, dos
comandos por preview y el mismo presupuesto de dos segundos; no aparece otro
flujo, writer, saldo ni lectura por fila desde aplicación. La regresión física
comprueba también esas lecturas preparatorias y prohíbe sorts en la proyección
ancha. La tanda `bounded-financial-readers-acceptance` aprobó los 44 casos
funcionales y físicos, incluidas las seis variantes de pago/corrección y el
rechazo posterior a desaplicación. El perfil posterior devuelve una fila sin
sorts en esa proyección. Sus tres fallos de volumen de cartera se conservan como
bloqueos separados y no se consideran aprobados por ese resultado funcional.
Falta el gate completo actualizado; rollback restaura sólo el lector, sin
migración o reversión de movimientos.

La corrección de un medio conserva el comprobante original y su snapshot; registra
el movimiento corregido asociado a su identificador y aplica el ajuste por
la fuente contable `WorkSessionClosureReconciliation` existente. Corregir un importe
no es un simple cambio del total del cierre: se valida el documento fuente y el
motor contable registra un ajuste ligado a la aplicación original y actualiza el
saldo de CxC/CxP que corresponda. El recibo y la aplicación originales permanecen
inmutables para auditoría. Si la nueva cuantía excede
lo aplicable a la factura, falta tercero para abrir cartera, o no se puede precisar
qué aplicación corregir, la operación se bloquea y pide resolver esa situación; no
se transforma la diferencia en ingreso/gasto ni se inventa un abono. Los valores
fiscales, productos e impuestos de la factura no se reescriben.
Una factura electrónica emitida de contado puede corregir el medio de pago en
el cierre, pero no su valor. Una diferencia de valor se resuelve en el proceso
fiscal o de cartera correspondiente. La factura a crédito conserva las
validaciones del saldo de cartera antes de ajustar su valor.

La confirmación de la conciliación es la única aceptación de sus correcciones: el
servidor vuelve a leer y bloquear las fuentes, valida importes y saldos, registra
actor, fecha, motivo, antes/después e idempotencia, y crea el trabajo contable
canónico en la misma transacción. Un fallo de aceptación no modifica parcialmente
cartera, caja ni comprobantes; un fallo posterior del procesamiento contable queda
visible y reintentable por el motor existente. Tras confirmar, el cierre y sus correcciones quedan
inmutables. Las diferencias genuinas que subsistan se muestran como sobrante o
faltante con observación y motivo. Si se marca la opción del faltante en efectivo,
se congela el reclamo al empleado activo vinculado con el usuario de la sesión.
La decisión prevalente de motor financiero único del 20 de octubre concentra
la apertura de esa cuenta por cobrar en `SqlAccountingPostingProcessor`, en la
misma transacción que su asiento cuando la fuente requiere contabilidad.
La aceptación del cierre conserva únicamente el reclamo y su fuente/trabajo;
un reclamo pendiente no es otra obligación de cartera. El sobrante no
genera cuenta por cobrar ni se descuenta automáticamente de nómina.

Cuando corregir el recaudo de una venta de contado abre CxC, la navegación
conserva la venta original y la transacción `Opening` identifica la conciliación
que realmente abrió la deuda. Su `OpeningEntryId`/`OpeningEntryLineNumber`
enlaza la partida de esa conciliación, no una partida de la venta de contado.
El processor proyecta una sola partida de apertura por venta por el neto de
todos sus medios corregidos. La identidad del documento distingue varias
ventas del mismo cliente; no se atribuye una deuda solo por tercero o importe.
Este vínculo se guarda en el comando de partidas y la misma transacción que
crea la obligación. El modo histórico sin contabilidad conserva la deuda sin
inventar un asiento ni su cuenta. No se reparan cierres históricos en replay.
La regresión local usa dos ventas de un cliente, una con dos medios que se
compensan parcialmente, y exige un único comando de partidas, ninguno en replay
y menos de dos segundos para procesar esa conciliación, sin carga concurrente.

## Comprobante manual y cierre — decisión del 26 de octubre de 2026

El comprobante manual no vincula una sesión operativa al capturar ni al
contabilizar. Sus partidas y cruces siguen en el motor financiero único, pero
no forman parte del cierre de la sesión de un usuario. La captura asistida de
pagos en cartera y cuentas por pagar conserva su asociación a sesión según
el flujo operativo correspondiente. Los comprobantes manuales ya contabilizados
que tengan una sesión histórica conservan esa relación y su trazabilidad;
no se reescriben cierres anteriores. El campo opcional del contrato persiste
para compatibilidad histórica, sin control de sesión en la vista manual.

## Pruebas obligatorias

1. Dos usuarios consecutivos en el mismo Edge crean sesiones diferentes.
2. Una caída y reinicio recupera la sesión abierta.
3. Toda venta y pago asistido operativo queda asociado al usuario y sesión correctos;
   un comprobante manual nuevo se contabiliza sin sesión.
4. El cierre totaliza por medio de pago sin mezclar sesiones.
5. La tirilla identifica usuario, sede y dispositivo opcional, y no contiene “caja”.
6. No existen tablas, APIs ni componentes canónicos de arqueo o cierre de caja.
7. Tarjeta y transferencia no se concilian sin decidir cada comprobante individual y
   el total verificado coincide con los importes canónicos del servidor.
8. Cerrar desde la vista central deja la autenticación activa y el siguiente flujo de
   dinero abre una sesión nueva.
9. La tirilla de conteo reproduce cada denominación y el total sin alterar el cierre.
