# Invariantes arquitectonicas de Auraly

Este documento contiene reglas transversales propias de Auraly. No reemplaza los disenos detallados de cada modulo: define sus propietarios canonicos y evita que una nueva funcionalidad cree motores, escrituras, catalogos o listas paralelas.

Estas reglas aplican a backend, workers, base de datos, integraciones, POS y admin. Una excepcion requiere una decision explicita con motivo, alcance, migracion, observabilidad y condicion de retiro.

## 1. Un motor canonico por capacidad

Auraly puede tener varios motores y varias colas. La invariante es que cada capacidad de dominio tiene **un solo motor canonico**.

- Un motor es el propietario de la decision, el orden, la idempotencia, la transaccion y el estado durable de una capacidad.
- Una cola es transporte y activacion. Tener varias colas, stages o perfiles de despliegue no crea varios motores si todos desembocan en el mismo contrato de aplicacion y estado canonico.
- Un handler agrega un tipo documental al motor existente. No es un motor nuevo.
- Un worker, hosted service o adapter para Service Bus, RabbitMQ o ejecucion in-process aloja el mismo motor. No puede reimplementar sus reglas.
- Escalar significa aumentar consumidores/particiones conservando claves de orden, leases, idempotencia y contratos; no bifurcar la logica.
- Ningun endpoint, modulo o integracion puede escribir directamente una proyeccion que pertenece a un motor para evitar su pipeline.

Antes de crear un processor, engine, worker, job table, queue o background service se debe identificar la capacidad propietaria. Toda funcionalidad nueva debe extender uno de los propietarios canonicos y sus puntos de extension; crear otro motor no es un punto de extension permitido para una tarea funcional. Si ninguna capacidad vigente parece ser propietaria, se detiene la implementacion y se eleva una decision arquitectonica explicita en vez de inventar un motor, writer, job o cola desde la pantalla, endpoint o modulo solicitante.

## 2. Mapa de propietarios actuales

| Capacidad | Motor y puntos de extension canonicos | Estado durable principal | Diseno vigente |
| --- | --- | --- | --- |
| Documentos operativos con efecto fisico y efectos intrinsecos | `DocumentProcessingEngine` + `DocumentProcessingWorker`; nuevos tipos implementan `IConfirmedDocumentHandler` | `DocumentProcessingJobs`, movimiento confirmado y cursor de procesamiento | `decision-cuatro-motores-operacion-contabilidad-fiscal-reporting.md` |
| Inventario | Se ejecuta dentro del motor documental. Las operaciones dedicadas convergen en `SqlInventoryOperationProcessor`; ventas, entradas y devoluciones aplican sus efectos desde su `IConfirmedDocumentHandler` canonico | `InventoryBalances`, `InventoryMovements`, `InventoryOperations` y sus lineas | `implementation/inventory-operations-engine-design.md` |
| Fiscal/DIAN | `FiscalProcessingCoordinator` + `FiscalGenerationWorker` + `FiscalSubmissionWorker` | `FiscalDocuments`, `FiscalDocumentProcesses`, snapshots, artefactos e intentos | `implementation/dian-fiscal-engine-design.md` |
| Finanzas y contabilidad | `AccountingProcessingCoordinator` + `SqlAccountingPostingProcessor` | `AccountingSourceDocuments`, `AccountingPostingJobs`, submayores y, cuando aplica, `AccountingEntries` y líneas | `implementation/accounting-operational-design.md` |
| Reporting de ventas | `SalesReportingProcessingCoordinator` + `SqlSalesReportingProcessor` | `reporting.SalesReportingJobs`, hechos y consolidados | `decision-cuatro-motores-operacion-contabilidad-fiscal-reporting.md` |
| Conversacional | Pipeline determinista descrito en el manual del agente | Conversacion, estado, facts, recibos y configuracion del agente | `agent-engine-manual.md` |
| Nómina | Calculador determinístico del módulo `Payroll`; las salidas extienden los motores contable y fiscal existentes | `payroll.Employments`, conceptos, reglas, novedades, liquidaciones, pagos y períodos electrónicos | `decision-nomina-electronica-integrada.md` |

Si aparece una nueva capacidad con semantica realmente distinta, primero se registra su limite, fuente de verdad, orden, idempotencia, transaccion, transportes y relacion con los motores existentes mediante una decision arquitectonica. No se crea implicitamente desde una pantalla o endpoint.

## 3. Motor documental e inventario

- Todo documento definitivo genera el movimiento/trabajo durable canonico y se procesa mediante `DocumentProcessingWorker` y `DocumentProcessingEngine`.
- Un nuevo tipo de documento que mueve inventario se integra mediante `IConfirmedDocumentHandler` y el registro DI existente. Un documento exclusivamente financiero entra directamente al unico motor contable. Ninguno crea otra tabla de jobs, poller, drain SQL, cola general ni engine.
- Los efectos de inventario se aplican solamente dentro de la transaccion ordenada del motor documental.
- `InventoryBalances` es la proyeccion autoritativa rapida y conciliable; `InventoryMovements` es el kardex durable. Ningun controller, API, admin, POS, importador o modulo los modifica por fuera de los handlers canonicos.
- La demanda de inventario de una presentacion vinculada se resuelve y agrupa en unidades del producto padre mediante `InventoryDemandResolver`. Los validadores reciben producto y cantidad y hacen esa resolucion internamente; UI, endpoints, SQL Server y SQLite solo suministran hechos y no replican la aritmetica.
- Toda validacion de una familia de inventario carga sus productos y saldos en lote. No se permiten consultas por linea ni recorridos de catalogo no afectados. El writer canonico vuelve a resolver producto padre y factor dentro de la escritura transaccional para preservar integridad ante concurrencia.
- Existe exactamente un `InventoryBalances` por negocio, bodega y producto, incluidas las bodegas del sistema; se aprovisiona con cantidad y valor en cero al crear cualquiera de los dos maestros, y con costo promedio inicial igual al costo de la ficha cuando existe. Toda consulta operativa de existencias lee esa proyeccion y nunca suma ni reconstruye el saldo desde `InventoryMovements`. Cada movimiento confirmado actualiza el balance y agrega el kardex en la misma transaccion; el conteo fisico converge por ese mismo motor.
- Conteos, ajustes, traslados, conversiones y danos reutilizan `SqlInventoryOperationProcessor`. Un nuevo tipo de operacion extiende contratos, reglas, handler y processor existentes.
- Ventas, entradas, devoluciones y otros documentos que afectan inventario conservan su handler documental canonico, pero no construyen un motor de inventario alterno.
- Un retry o fallo de DIAN/contabilidad nunca reaplica inventario, pagos, caja o cartera ya procesados.
- Los bloqueos de bodega/producto, orden canonico, costo reconocido, secuencia e idempotencia se preservan en cualquier extension.

## 4. Motor fiscal/DIAN

- Facturas, notas credito y futuros documentos fiscales comparten `FiscalProcessingCoordinator`, workers, leases, procesos, artefactos e intentos.
- Generacion y envio son stages del mismo motor fiscal; sus colas pueden ser distintas sin convertirse en implementaciones distintas.
- Service Bus y RabbitMQ son adapters de transporte. Ambos deben resolver los mismos coordinators/workers y producir la misma semantica durable.
- No se crea un worker DIAN por modulo comercial, tipo de documento, tenant o modo SaaS/on-premise.
- Un nuevo documento fiscal extiende el snapshot/contrato y las reglas del motor existente. No crea tablas paralelas de folios, estados, intentos o artefactos.
- Reintentos, timeouts ambiguos, track IDs, firma, CUFE/CUDE y estados DIAN se resuelven en el motor fiscal, nunca en controllers o UI.

### Facturacion y marca de los comprobantes

La bandeja de facturacion y las devoluciones son rutas criticas. Los cambios visuales
de comprobantes deben ser quirurgicos: no alteran la confirmacion de la venta,
facturacion de pedidos, devolucion, idempotencia ni efectos operativos o fiscales.

- Las API que confirman ventas, pedidos o devoluciones no consultan ni reciben el
  logo. El dato de marca se incorpora exclusivamente al armar la impresion o la
  representacion grafica, despues de la confirmacion autoritativa.
- En POS web y aplicacion instalada sin caja preparada, la entrada al POS inicia
  una sola comprobacion condicional del logo por tenant. Si falta o cambio, esa
  misma peticion obtiene los bytes y actualiza Cache Storage del navegador; si
  no cambio, el servidor responde sin leer Blob. No hay revalidacion al facturar,
  devolver ni imprimir.
- La vista independiente de pedidos prepara esa misma copia al abrirse cuando
  trabaja online, antes de facturar o imprimir. Si la caja esta preparada para
  la sede seleccionada, usa la copia protegida de Edge y no consulta la marca
  en el navegador.
- La caja preparada guarda el logo en su paquete local al prepararse. Entrar al
  POS preparado no consulta ni valida el logo; el impresor toma la copia local
  al armar el comprobante. Los cambios posteriores llegan por la sincronizacion
  de configuracion existente, se guardan en el mismo paquete protegido y
  actualizan la copia activa. Una reconexion recupera la version pendiente.
- Al imprimir se toma la imagen ya disponible para ese tenant. Si falta, se
  presenta el nombre de la empresa. La consulta existente del nombre del tenant
  al imprimir se conserva en las rutas online; la caja preparada usa sus datos
  locales. Esa consulta no descarga ni valida el logo. Un fallo de marca o de
  impresora nunca cancela ni repite una operacion ya confirmada.
- Toda modificacion de esta frontera exige una regresion que compruebe los
  caminos web, instalada online y preparada, el aislamiento por tenant, el
  numero de peticiones y la independencia de la confirmacion respecto de la
  impresion. Se mide por separado el tiempo de confirmacion y el de impresion.

## 5. Motor financiero-contable

- Todo asiento automatico converge en `AccountingProcessingCoordinator` y `SqlAccountingPostingProcessor`.
- Por decisión del 2026-11-13, toda cuenta automática se elige con la
  configuración vigente al contabilizar y su intervalo efectivo para la fecha
  del documento. Aceptar no congela esos mappings. Los intentos revertidos no
  fijan cuentas para el siguiente; el resultado aplicado guarda solo sus
  bindings usados. Las cuentas explícitas y los auxiliares originales de las
  obligaciones que se cancelan se conservan. Replay de un trabajo terminado no
  resuelve de nuevo ni cambia historia. No se reprocesan documentos antiguos
  automáticamente como efecto de este cambio de política.
- La cartera comercial sin contabilidad activa converge en esos mismos
  componentes, jobs y submayores. El modo del trabajo se congela al aceptar la
  fuente; activar contabilidad después no contabiliza retroactivamente el
  historial comercial.
- Los recaudos de CxC y pagos de CxP usan un contrato nativo `payments[]`. La
  implementación anterior admite varios medios por factura y uno para varias.
  El objetivo del 2026-11-09 en la sección 14 de
  `implementation/accounting-open-vouchers-design.md` admite hasta diez formas
  del tenant. La decisión posterior del 2026-11-16 limita los recaudos nuevos:
  una factura admite varias formas y varias facturas admiten una sola forma;
  los cruces sin dinero no cuentan como forma. Los egresos y fuentes ya aceptadas
  conservan su contrato. Su sección 14.0 conserva la presentación de pagos POS,
  pero exige el mismo catálogo por tenant y las reglas canónicas de cada
  operación en administración y POS/Edge. Sus contratos/proyecciones se adaptan
  coordinadamente; no se conserva un catálogo o validador financiero alterno.
  Sus botones siguen representando tipos técnicos; dentro de cada tipo se
  selecciona la forma del tenant sin truncar bancos/datáfonos a cinco opciones.
  Por decisión expresa del usuario del 2026-11-09, las cuentas de esas formas
  se resuelven por lote contra el catálogo vigente al contabilizar, dentro de
  la transacción canónica. Un intento revertido no fija su configuración para
  el siguiente. Una operación ya aplicada conserva su resultado y replay no
  vuelve a resolver cuentas ni repite efectos. No se guarda una copia completa
  de configuración de formas por operación.
  La consulta del catálogo usa `PaymentMethodAccountReadiness` como predicado
  puro sobre `PostingAccountEligibility`: no toma bloqueos de primer uso.
  El motor financiero bloquea explícitamente las filas concretas de cuentas
  seleccionadas con `UPDLOCK/HOLDLOCK` dentro de su transacción. Leer opciones
  no bloquea su configuración ni sustituye esa validación al contabilizar.
  La captura administrativa conserva Pagar / Ir a pagar y registra importes
  sin vuelto/redondeo de venta; el POS conserva su captura de venta vigente.
  Las diferencias se clasifican por concepto e importe explícitos; sólo elegir
  Anticipo crea ese crédito. Ajuste al peso usa su partida/mapping y no un
  anticipo automático. No se confirma una diferencia sin clasificar.
  El recibo de caja admite cualquier tercero activo y representa una entrada
  de dinero; no exige crear un rol de cliente. Las validaciones comerciales
  corresponden a las obligaciones y anticipos que se vinculan, según la
  decisión corregida de la sección 14.2 del diseño de comprobantes.
  `CustomerPaymentTenders` y `SupplierPaymentTenders` guardan una fila por medio,
  vinculada al encabezado correspondiente, como `SalesPayments` en facturación.
  Ambos conservan `WorkSessionId` cuando nacen en una sesión y el cierre lee los
  documentos aceptados sin bloquearse por el estado asincrónico del asiento.
- El POS ejecuta recaudos y pagos a proveedores exclusivamente online mediante
  el proxy autenticado de Edge. No existe captura, cola ni sincronización offline
  de esos movimientos.
- Un nuevo documento contabilizable agrega su regla de posting al motor existente y reutiliza `AccountingPostingJobs` y la unicidad por documento fuente.
- Su fuente inmutable pertenece a `AccountingSourceDocuments`; el job contable no depende por FK de `DocumentProcessingJobs`.
- `accounting.SourcePartyIndex` es un índice de lectura derivado de las fuentes manuales inmutables, sin importes ni edición independiente. Lo alimenta `AccountingSourcesAccept` en la misma aceptación; el backfill de esquema usa la misma función `accounting.ManualVoucherPartyReferences`. No tiene worker, cola, estado ni reparación en replay. Los nuevos lectores requieren completar ese backfill antes del corte.
- Los conceptos de contrapartida y anticipo pertenecen al catálogo del tenant
  `reference.FinancialConcepts`. Preparan partidas del comprobante existente;
  su efecto lo determina la función del auxiliar y el normalizador canónico.
  `accounting.SourceConceptIndex` conserva solamente pertenencia a la fuente
  inmutable y su único writer es `AccountingSourcesAccept`. No guarda otro
  saldo, no clasifica historia por nombres ni se repara durante replay. La
  selección y sus límites están en la sección 14.8 del diseño de comprobantes.
- `accounting.SourcePositionIndex` deriva exclusivamente los destinos e importes
  de los cruces sin dinero, ajustes explícitos por concepto y anulaciones de soporte aceptados. No es otro saldo ni captura: aceptación y
  backfill usan `ManualVoucherCreditTargets`, y `ObligationAvailability` calcula
  una sola reserva compartida con pagos/ajustes hasta identificar su transacción
  aplicada. No se escribe desde borradores, endpoints, replay o un job separado.
- No se crea un posting service por modulo, un asiento directo desde un endpoint ni una segunda tabla de trabajos contables.
- La contabilidad corre en su transaccion durable e idempotente. Un fallo o configuracion pendiente no reaplica los efectos operativos ya confirmados.
- Los transportes SaaS, on-premise e in-process ejecutan el mismo processor y no contienen reglas contables.

## 6. Colas y transportes

Se permiten varias colas cuando representan responsabilidades o stages diferentes: procesamiento documental, fiscal, contable, campanas, integraciones u otros trabajos durables. Se aplican estas reglas:

- La cola no es la fuente de verdad del negocio. SQL conserva trabajo, orden, estado e idempotencia; el broker activa.
- Cada mensaje identifica un trabajo durable y su consumidor es seguro ante entrega al menos una vez.
- El orden se define por la clave del dominio —por ejemplo negocio, entidad legal, documento o conversacion— y no por una cola global para todos los tenants.
- Retry, backoff y dead-letter pertenecen a la politica del proceso. No se agrega otra cola para esconder un error permanente o saltar un trabajo bloqueante.
- Service Bus, RabbitMQ e in-process son perfiles del mismo contrato. Las diferencias de infraestructura se resuelven en adapters.
- Una cola nueva requiere propietario, contrato, clave de idempotencia, orden, retencion, retry, dead-letter, metricas y runbook.
- En clientes web, push es el propietario de las invalidaciones operativas y no se complementa con polling periódico. Solo el heartbeat propietario de un lease activo puede repetir I/O: agenda después de completar, corre mientras el lease existe, vence antes que este y se detiene al fallar o liberar. Todos los canales WebSocket/SSE reutilizan una política única de reconexión con backoff, sin intentos simultáneos y con un número finito de fallos; al agotarse, un nuevo ciclo requiere visibilidad, conectividad o acción explícita.
- Cada pantalla mantiene una sola instancia consultante por recurso y reutiliza la respuesta autoritativa de los comandos. Vistas ocultas, contadores y remounts no pueden duplicar lecturas ni convertir una invalidación en varias solicitudes.

### 6.1 Nómina

- `Payroll` no crea un motor documental, contable o fiscal alterno.
- La liquidación se calcula sin worker y queda reproducible mediante snapshots y
  reglas versionadas.
- La aprobación crea fuentes/trabajos contables durables; solamente
  `SqlAccountingPostingProcessor` escribe asientos.
- La emisión de nómina electrónica usa coordinador, procesos, artefactos, firma,
  intentos y transportes fiscales canónicos. Solo una respuesta DIAN aceptada
  equivale a presentación; generar o firmar el snapshot mensual no basta.
- Certificado, endpoint y ambiente se reutilizan del emisor fiscal versionado;
  `SoftwareID`, PIN seguro y `TestSetId` se configuran y congelan por la familia
  de nómina.
- Horarios de agenda no son registros laborales y no alimentan el cálculo.
- El objetivo del 2026-11-09 de `decision-nomina-electronica-integrada.md`,
  sección 13, reúne deducciones en Novedades y amplía perfiles/centros por línea
  y pago por grupo transferencia/efectivo. No crea otro motor; pago exige
  causación Posted y su cuenta original. Pendiente/confirmado no se muestran
  como contabilizado/pagado por existir una fuente. La selección de grupos usa
  `payroll.PayableRunEmployees` en detalle y aceptación del lote existente;
  su alcance y los pendientes del resto del contrato están en las secciones
  13.9–13.10. Las formas del tenant se resuelven al contabilizar en el processor
  existente; el débito cancela el auxiliar del asiento de causación original.
  PaymentBatchPostingStatus es la lectura compartida de pago aplicado: un lote
  confirmado requiere job PayrollPayment Posted. Historial/reportes no derivan
  pago de la reserva de integrantes y no persisten otro estado Paid.
  No modifica la evidencia histórica del slice mínimo.
- La condición contractual de auxilio se evalúa en `PayrollCalculator`, sin
  duplicar las reglas de elegibilidad en UI o SQL. El cálculo conserva la
  versión laboral, la comprueba al guardar y aprobar, y persiste por conjunto
  dentro de la transacción del run; máximo 500 contratos por comando (13.11).
  Un cambio contractual exige recalcular borradores; el replay aprobado
  conserva su resultado y no vuelve a resolver ni escribir la liquidación.
- La selección por liquidación pertenece a `payroll.RunEmploymentInputs` y
  se confirma atómicamente con el cálculo existente. Candidatos paginados y
  cálculo comparten `payroll.EligibleRunEmployments`; una selección de cliente
  no sustituye elegibilidad, permisos ni versión del run (13.12).
- Los días editables son entradas de esa misma liquidación, no cambios sobre
  RunEmployees que el próximo cálculo pueda perder. La edición individual usa
  el calculador y writer existentes; la respuesta autoritativa conserva los
  demás trabajadores. Antes de aceptar se validan las huellas vigentes de
  conceptos, novedades, autorizaciones y parámetros de cálculo; no incluyen
  ni congelan cuentas o formas de pago (13.13, en validación).

## 7. Catalogos, tablas y dropdowns

Las fichas de `Products` y todos sus maestros relacionados (categorías,
marcas, unidades, códigos de barras, identificadores, enlaces, IVA, canales,
ofertas, imágenes, alias y relaciones con proveedores) pertenecen al tenant y
conservan el mismo ID al cambiar de sede. `Parties` y sus roles de cliente,
proveedor, vendedor, transportador, empleado y mesero también pertenecen al tenant.
`ProductPrices` es la única tabla de producto cuyo valor publicado se identifica
por sede. Las ventas, compras, inventario, documentos y demás operaciones
siguen usando el `BusinessId` seleccionado y validan que los maestros
referenciados pertenezcan a su tenant. La creación de sedes no duplica fichas.

Todo selector de datos de negocio debe consumir un catalogo canonico persistido. No se permiten listas quemadas de opciones en TypeScript, C#, prompts, JSON de UI o componentes.

La existencia de una lista quemada actual no la convierte en patron valido. No se agregan nuevos consumidores de ella; cuando una tarea toque ese selector o su contrato, debe migrarlo al catalogo canonico dentro del mismo slice o registrar de forma explicita el bloqueo y la migracion pendiente.

### 7.1 Regla de UI

- Todo filtro de tercero usa el combo canónico de `Parties` con el rol correspondiente y envía su ID; no se sustituye por una caja de texto de nombre o identificación. La búsqueda escrita pertenece al combo paginado.
- Todos los filtros de una colección se combinan en servidor sobre el conjunto completo autorizado, antes de contar, ordenar y paginar. Nunca se filtra solamente la página cargada en la grilla; totales y exportaciones conservan el mismo alcance.
- Un `select`, combobox, radio group o dropdown que elija un valor de negocio carga sus opciones desde API/query respaldada por tabla.
- La API entrega como minimo codigo/ID estable, label, estado activo y orden; tambien scope de tenant/business y metadata cuando aplique.
- El frontend no mantiene arrays paralelos `{ value, label }`, mapas de traduccion de estados ni switches para reconstruir el catalogo.
- La validacion del backend usa el ID/codigo canonico y verifica existencia, vigencia, scope y autorizacion. No confia en el label enviado por UI.
- Las reglas, relaciones y condiciones de negocio persisten y comparan exclusivamente IDs o codigos canonicos. `Name`, `Label` y otras descripciones se consultan desde el catalogo propietario para presentacion; no se copian a la regla ni participan en su elegibilidad.
- Valores inactivos usados historicamente se pueden mostrar en registros existentes, pero no ofrecer para nuevas selecciones.
- Catalogos grandes usan busqueda/paginacion; los pequenos pueden cachearse con una politica explicita de invalidacion y scope.
- Cualquier selector de terceros usa `Parties` como identidad canonica y filtra el rol operativo requerido (`Customer`, `Supplier`, `Seller`, `Carrier`, `Employee`, `Waiter` o `User`). Siempre busca y pagina en servidor; un endpoint de opciones no puede precargar en segundo plano la lista completa de terceros.
- El valor persistido por cada flujo sigue siendo el identificador que le pertenece: `PartyId` cuando el contrato consume la identidad, o el ID del rol (`CustomerId`, `SupplierId`, etc.) cuando consume esa relacion operativa. El selector no crea identidades ni codigos paralelos.

Los menus de acciones de interfaz —por ejemplo editar, ver o eliminar— y opciones puramente visuales que no se persisten ni representan dominio no son catalogos de negocio.

### 7.2 Enums

Un enum es valido solamente para un conjunto tecnico o de workflow cerrado, universal, no administrable y exhaustivo en compilacion.

- Si el valor aparece en un dropdown de negocio, tiene label administrable/traducible, puede activarse, ordenarse, variar por tenant o crecer sin despliegue, debe estar respaldado por tabla.
- Cuando conviven enum y tabla, la tabla es la fuente de opciones y metadata; el enum solo aporta tipado para codigos estables. Deben existir constraint/FK y pruebas que impidan divergencia.
- Un estado interno de maquina que nunca selecciona el usuario puede permanecer como enum y constraint `CHECK` sin tabla, siempre que sea realmente cerrado.
- No usar enum para maestros como motivos, categorias, ubicaciones, impuestos, unidades, medios configurables, responsabilidades fiscales o tipos administrables.

### 7.3 Diseno minimo de tablas de catalogo

Segun el alcance, un catalogo incluye:

- ID estable y `Code` unico e inmutable;
- `Name`/`Label` y, si aplica, descripcion;
- `IsActive` y `SortOrder`;
- scope global, tenant o business expresado con claves y constraints;
- metadata tipada necesaria, sin JSON generico como salida facil;
- auditoria/row version cuando sea administrable;
- foreign keys desde las entidades que lo consumen.

Los catalogos globales/oficiales se cargan mediante seeds idempotentes del proyecto SQL con codigos oficiales o IDs deterministas. Los catalogos del negocio se administran por casos de uso autorizados. No se insertan datos faltantes silenciosamente durante una consulta o startup.

## 8. Una regla y una escritura, un propietario

- Una regla no se copia entre handler, processor, controller, frontend, SQL, seed o integracion. Se invoca al propietario o se comparte un contrato estable.
- Una tabla/proyeccion tiene un unico writer logico. Otros modulos solicitan el efecto mediante el caso de uso o evento canonico.
- Un adapter traduce; no decide. Un orchestrator coordina; no reimplementa las reglas internas del motor.
- Los tests expresan expectativas y contratos, pero no copian el algoritmo productivo para calcular el mismo resultado.
- Una migracion temporal de ruta exige telemetria, compatibilidad definida y condicion de retiro. No quedan dos rutas activas indefinidamente "por seguridad".

La recuperación local de formularios de inventario, órdenes de compra y recepciones
de compra pertenece a IndexedDB. La página propietaria serializa las escrituras
por clave, conserva solo la última captura pendiente y la vacía al cerrar la
ventana; abrir el formulario espera esa escritura antes de leer. El cierre de la
ventana no espera a IndexedDB ni envía un borrador al servidor. Las acciones que
guardan o confirman en el servidor usan su caso de uso y retiran la copia local
después de la aceptación; «Guardar borrador» de las otras operaciones de
inventario sigue siendo una acción local. Las claves de compras aíslan usuario y
negocio; el antiguo borrador
de `localStorage` se importa una sola vez al abrirlo y se elimina únicamente tras
guardar la copia en IndexedDB.

La captura de saldos iniciales conserva Guardar borrador y Aprobar saldos en el
agregado contable canónico. Su recuperación automática reutiliza el coordinador
local y el almacén genérico de capturas existente; no crea otro writer contable.
Las claves aíslan tenant, usuario, sede y fecha efectiva. Se recupera primero la
fecha elegida y después la captura contra la versión vigente del borrador. Una
versión distinta exige elegir explícitamente qué captura continuar; una apertura
aprobada o contabilizada nunca se reemplaza con la copia local. Guardar o aprobar
retira la copia del equipo después de la aceptación del servidor, sin bloquear
el resultado contable si el almacenamiento local falla. Las escrituras locales
se consideran completas al confirmar la transacción de IndexedDB.

### Autorizacion administrativa

- Cada permiso nuevo se registra en el catalogo canónico. Los permisos operativos
  aplicables al tenant se asignan a `ADMINISTRATOR` por sincronización determinista,
  salvo `agents.*`, `conversations.*`, `leads.*`, `campaigns.*` y `reservations.*`:
  Atención y crecimiento permanece disponible para habilitación expresa, sin
  concesión automática. No se mantiene otra lista manual incompleta de permisos.
- Liberar un pedido ocupado es una capacidad fija de Administrador y
  Administrativo con lectura de pedidos en la sede autorizada. El resolvedor
  de acceso de Identidad la deriva de los roles vigentes y no guarda
  asignaciones adicionales de permisos.
- Los entitlements controlan la disponibilidad comercial de los módulos, pero no
  conceden por sí solos los permisos de Atención y crecimiento.
- Los recursos `tenants.*` y `platform.*` pertenecen exclusivamente al alcance de
  plataforma. El administrador de `@auraly` recibe los permisos de plataforma y
  los operativos no optativos; al operar
  sobre un tenant seleccionado autorizado, sus permisos efectivos abarcan todas las
  acciones de ese tenant. Esta regla nunca habilita a un administrador cliente para
  cruzar tenants.

## 9. Preflight para motores y catalogos

Antes de implementar:

1. Buscar engine, processor, worker, handler, coordinator, registros DI, jobs, colas, tablas, endpoints y tests equivalentes.
2. Identificar la capacidad y el propietario del mapa anterior.
3. Verificar si el cambio es un nuevo tipo/handler/stage del motor actual o una capacidad realmente nueva.
4. Localizar todas las escrituras a las tablas afectadas y evitar un segundo writer.
5. Para una opcion de UI, localizar tabla, seed, query/API, permisos, filtros de scope y consumidores. Si no existen, disenar el slice completo; no empezar por el array del frontend.
6. Definir idempotencia, orden, transaccion, retry, dead-letter, observabilidad y prueba de no duplicacion.
7. Actualizar la decision detallada propietaria cuando cambie el contrato o la topologia.

## 10. Definition of Done especifica

- [ ] La capacidad reutiliza el motor canonico y sus puntos de extension.
- [ ] No se agrego otro engine, processor, job table, writer o cola con responsabilidad duplicada.
- [ ] Los adapters de transporte no contienen reglas de negocio.
- [ ] Inventario, DIAN y contabilidad no pueden reaplicarse entre si durante retries.
- [ ] Toda opcion de negocio visible en UI proviene de tabla/API; no existe una lista quemada nueva.
- [ ] Los enums expuestos como catalogo estan respaldados por tabla o fueron justificados como estado tecnico cerrado.
- [ ] IDs/codigos, scopes, FKs, activacion, orden y seeds del catalogo son consistentes.
- [ ] Hay pruebas de idempotencia, concurrencia, orden, retry y no duplicacion proporcionales al proceso.
- [ ] Documentacion, DI, schema, seeds, backend y frontend quedaron alineados.
- [ ] Se audito el diff final, despues de implementar, contra `AGENTS.md`, estandares, estas invariantes y las decisiones propietarias; todo incumplimiento fue corregido y los checks afectados se repitieron.

## Referencias canonicas

- `docs/decision-motor-documental-ordenado-y-efectos-intrinsecos.md`
- `docs/decision-motor-documentos-orden-inventario-contabilidad.md`
- `docs/implementation/inventory-operations-engine-design.md`
- `docs/implementation/dian-fiscal-engine-design.md`
- `docs/implementation/accounting-operational-design.md`
- `docs/decision-despliegue-onpremise-seguridad-maestros-semillas-calidad.md`
- `docs/agent-engine-manual.md`
