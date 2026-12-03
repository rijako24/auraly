# Diseño del motor fiscal DIAN

Fecha de actualización: 2026-10-24.

## Aceptación compartida de documento soporte — prerrequisito local

Para incorporar el comprobante manual sin copiar la persistencia fiscal,
`SqlFiscalDocumentStore.InsertPurchaseSupportSourcesAsync` concentra la inserción
de raíz, snapshot de soporte y proceso existentes. Recepción, cargos, gastos,
devolución, anulación y habilitación conservan sus calculadores, numeración,
reserva de cupo, snapshots tipados y transacción de aceptación. El participante
no abre ni confirma otra transacción, no aplica cartera/asientos ni publica
señales. No crea otro motor, writer, tabla o cola.

Cada conjunto recibido se proyecta por lote, valida tenant/sede y
emisor, y verifica el número de filas en las tres inserciones. No hay lecturas
ni escrituras por concepto. Los productores conservan sus límites existentes,
sin imponer otro ni fragmentar su escritura fiscal. El bloque de dos/diez costos
requiere un comando de persistencia; la cabecera conserva su comando independiente,
sin ampliar el presupuesto vigente de la
captura fiscal. Textos se proyectan sin truncarlos antes de validar los límites
de las tablas. Replay sigue resuelto por cada aceptación anterior y no invoca
esta escritura para reparar un documento terminado.

La regresión SQL/API pasó 54/54 casos (`auraly-support-source-owner-regression-final`):
recepción/cargos/gastos/devolución/anulación/habilitación, consecutivos y cupos,
incluida generación XSD/firma/CUDS por los mismos workers. Un fallo inyectado
en la inserción del snapshot del último cargo revierte cabecera, raíces,
snapshots, procesos y aceptación; reintentar y repetir conserva una única
aceptación. Los conjuntos de dos/diez cargos comprueban una escritura fiscal
por conjunto, además de la escritura independiente de cabecera.

La primera corrida pasó 53/54: el contador global de la prueba de una/veinte
partidas incluyó una llamada de autorización al expirar su caché. La medición
se acotó al trace de la petición y cuenta esa llamada por separado (máximo
una); no cambió autorización, caché ni el límite de dos segundos del HTTP
completo. Pasaron los dos casos aislados y la repetición del grupo completo.

La auditoría del participante y sus seis productores comprobó que conservan
fecha, tipo técnico, snapshot, emisor, ambiente y TestSetId de habilitación.
El único INSERT de snapshots de soporte del runtime reside en este participante,
con prueba arquitectónica; la transacción sigue perteneciendo al productor.
No se cambiaron contratos públicos, esquema, fórmula tributaria ni frontend.
El rollback de código conserva el esquema y las fuentes inmutables existentes.
Esta evidencia cubre este prerrequisito; no habilita el tipo manual sin su
captura fiscal completa ni sustituye la auditoría global del rediseño.
Pasaron también 876/876 pruebas de dominio/arquitectura
(`auraly-support-source-foundation`) y la compilación Release de la API
(`auraly-support-source-release-build`), sin errores. La compilación conserva
las cuatro advertencias preexistentes de `System.Security.Cryptography.Xml`
8.0.4; esta implementación no cambia dependencias. No se desplegó.

## Flujo vertical conectado

1. POS Edge emite una venta, congela el snapshot fiscal, calcula CUFE/QR y conserva venta, consecutivos y outbox en SQLite.
2. El uploader durable envía el mismo `DocumentId` a `POST /api/pos/v1/sales`; un timeout no elimina ni renumera la venta local.
3. La API autentica dispositivo, empresa, caja, bodega y permiso; persiste la cabecera, el snapshot, el trabajo operativo y el proceso fiscal en SQL Server. Las líneas, pagos y demás efectos económicos se confirman dentro del trabajo operativo.
4. El servidor conserva como autoritativo el CUFE creado una sola vez en POS Edge y ejecuta `Auraly.Fiscal.Core` solamente para compararlo, sin reemplazarlo. Una diferencia termina en `FiscalIntegrityConflict` y no produce inventario, pago, XML ni envío.
5. El motor comercial procesa una sola vez inventario, pagos y outbox servidor.
6. `FiscalGenerationHostedService` adquiere `PendingGeneration` con lease SQL. Para una factura de venta exige que la operación esté `Completed`; entonces genera UBL 2.1 desde el snapshot, valida los XSD oficiales, firma XAdES-EPES y persiste XML y hashes.
7. `FiscalSubmissionHostedService` adquiere `PendingSubmission`, crea un ZIP determinístico y registra el intento antes de usar la red. Antes de una primera transmisión de factura de venta vuelve a exigir `Completed`, incluso si un XML firmado quedó persistido de una versión anterior. Si ya existe una clave de envío, permite consultar el resultado de ese envío sin volver a transmitir. En habilitación ejecuta `SendTestSetAsync`: el HTTP/SOAP exitoso y su `ZipKey` sólo prueban recepción, por lo que el worker consulta después `GetStatusZip`. Una respuesta individual válida prueba el documento; el código `2` prueba que el set está aceptado, pero no demuestra que un documento adicional enviado después del cierre haya sido incorporado. En producción ejecuta `SendBillSync`. La respuesta `DianResponse` es terminal si DIAN acepta o rechaza definitivamente; el código `98` indica procesamiento pendiente y el worker consulta `GetStatus` por la clave recibida, sin reenviar el ZIP. Las consultas tienen espera creciente y un máximo de veinte intentos; después requieren reintento explícito. Ambos caminos usan el mismo XML, firma, ZIP, worker e historial durable.

El perfil XAdES-EPES interoperable con la DIAN es único para todos los proveedores de certificado: RSA-SHA256, digest SHA-256 en documento, `KeyInfo` y `SignedProperties`, transformación enveloped para el documento, certificado hoja más `RSAKeyValue` en `KeyInfo`, certificado hoja en `SigningCertificate`, `DataObjectFormat` `text/xml`/`UTF-8`, rol `supplier` y canonicalización inclusiva con el contexto de namespaces heredado. No se bifurca por emisor del certificado. El 2026-09-12 este perfil se verificó contra habilitación real con el certificado de Megafruver: el envío generado por el firmador canónico de Auraly fue aceptado con `StatusCode=00`, `TrackId=d05c7e93-b050-493e-8868-a54817973585` y aceptación del set `cca705a6-4bc7-4af8-a0b8-92365e8ad342`.
8. Aceptación, rechazo, pendiente o reintento quedan en `FiscalDocumentProcesses`, `FiscalTransmissionAttempts`, `FiscalArtifacts` y outbox servidor.
9. El servidor notifica cambios fiscales mediante el transporte push configurado; POS Edge descarga entonces los estados posteriores a su cursor durable y los aplica en una transacción SQLite. No existe sondeo periódico.
10. La API local de POS expone el estado a la pantalla y la reimpresión usa exclusivamente el snapshot local original.

La solicitud HTTP de carga no permanece abierta mientras DIAN procesa. Los workers pueden extraerse después a Azure Functions, WebJob, servicio Windows o contenedor sin cambiar los contratos de aplicación.

### Consulta explícita después de un resultado de envío desconocido

El reintento existente de un `PendingDianResult` detenido (`NextAttemptAt=NULL`)
reactiva exclusivamente una consulta. Conserva su clave de seguimiento; si una
transmisión de producción no devolvió clave, usa el CUFE/CUDE/CUDS inmutable
de la raíz que ya tiene XML firmado. No regenera XML ni cambia consecutivos,
fuentes o efectos económicos. La consulta de nómina de producción conserva su
restricción explícita: no se habilita por esta regla. Habilitación necesita su
ZipKey y no lo sustituye por el identificador del documento. Un lease vigente
o una consulta ya programada no se reinician al repetir la solicitud.

En `GetStatus`, los códigos `66` (NSU no encontrado) y `90` (TrackId no
encontrado) no prueban un rechazo del documento. El adapter devuelve resultado
pendiente, conserva la clave consultada y exige reintento explícito. El worker
no programa otra consulta, y el almacén no adquiere pendientes sin fecha de
reintento; señales duplicadas tampoco los reactivan. Los rechazos reales y
las respuestas de envío conservan su tratamiento existente. Esta interpretación
se apoya en el protocolo de respuesta de GetStatus del
[anexo técnico DIAN 1.9](https://www.dian.gov.co/impuestos/factura-electronica/Documents/Anexo-Tecnico-Factura-Electronica-de-Venta-vr-1-9.pdf).

La extensión reutiliza servicio/autorización, transacción de reintento,
`FiscalSubmissionWorker`, intentos y artefactos canónicos. No añade tablas,
colas, estados ni consultas SQL al camino: el reintento mantiene una actualización
acotada por documento y la lectura autoritativa existente; adquisición y consulta
mantienen sus comandos. El rollback de código no cambia snapshots o XML, pero
debe detener primero las consultas pendientes: una versión anterior interpreta
incorrectamente los códigos de búsqueda ausente. Ningún despliegue modifica
resultados productivos o reenvía documentos automáticamente.

La regresión local de este incremento aprobó 67 casos de aplicación/contrato
y 13 SQL/API. Los dos casos de resultado desconocido se reforzaron y repitieron:
aceptación y búsqueda ausente, aislamiento por sede, habilitación sin ZipKey,
solicitud repetida sin reprogramar, señal duplicada detenida, reactivación
explícita y conservación de XML e intento original. El reintento del almacén
retuvo dos comandos SQL y el límite local de dos segundos en ambos casos.
Las pruebas de consumidor final y búsqueda ausente reprodujeron primero sus
fallos con la lógica anterior. Esta evidencia no certifica resolución de los
documentos productivos ni sustituye el ensayo del resto de la migración.

## Snapshot e inmutabilidad

Auraly no reconstruye una factura histórica leyendo maestros actuales. El payload congelado contiene emisor, adquirente, autorización/rango, número DIAN, fecha/hora, moneda, líneas, cantidades, unidades, precios, descuentos, impuestos, totales, software y datos mínimos de pago.

La identificación del adquirente se valida con una sola regla de
`PosSaleFiscalMappings`, compartida por la verificación fiscal antes del commit
online, la emisión fiscal offline, servicios y la generación XML. FAK21 del anexo
1.9 exige 3–30 caracteres; la cédula de ciudadanía colombiana (13) admite sólo
dígitos. Los documentos extranjeros conservan sus letras. La regla comprueba
el formato, no consulta la existencia de una persona en un registro civil.
El error se presenta en español y no cambia la identificación ni convierte al
cliente en consumidor final. El rechazo antes de emitir conserva borrador y
numeración; un snapshot histórico inválido requiere información verificable,
sin reescribirlo ni reenviarlo por efecto del despliegue. Los comprobantes
comerciales sin documento fiscal conservan su captura.
El POS muestra ese mismo mensaje dentro del diálogo de pago mediante su campo
`submissionError` existente; una confirmación rechazada conserva los importes
y el borrador y no inicia la impresión, tanto al elegir imprimir como sin imprimir.

La captura nueva de consumidor final usa la misma identidad fiscal al no elegir
cliente y al seleccionar explícitamente su tercero del maestro. El lector común
`SqlSaleUblPartyReader` reconoce su identificación fiscal y reutiliza la
proyección común `FinalConsumer`: persona natural, identificación 13, responsabilidad
R-99-PN y tributo ZZ / No aplica. Conserva la sede y los contactos seleccionados;
la clasificación administrativa de Party no sustituye esa identidad fiscal.
No agrega consultas ni modifica terceros o snapshots ya aceptados. Una factura
histórica rechazada exige su tratamiento explícito y auditado antes del reenvío;
actualizar el lector no reescribe ni reintenta esos documentos.

La proyección de consumidor final pertenece a `PosSaleFiscalMappings`, compartida
por la captura y la generación XML de factura, servicios y notas. Su identificación
oficial determina esa proyección; no se infiere por el nombre del tercero. El
generador aplica los mismos metadatos DIAN al documento inmutable, conservando
identificación, dirección/contactos, números, CUFE, líneas e importes. Así, un
reintento explícito puede generar un XML válido cuando la captura conservaba
la identificación de consumidor final con metadatos fiscales incompatibles;
no se cambia el snapshot ni se crean efectos comerciales o contables. No modifica
los artefactos aceptados ni dispara reenvíos automáticamente. La regresión cubre
el snapshot original intacto, consumidor vigente/anterior y replay sin regeneración.

Cuando el emisor aplica ajuste al peso, el snapshot comercial y el fiscal congelan
el mismo valor. El UBL publica `PayableRoundingAmount` y valida que el total a pagar
sea total con impuestos más dicho ajuste; cero se omite. El motor nunca inventa un
ajuste durante la generación ni modifica bases o impuestos para forzar el balance.
La nota crédito de una devolución publica el ajuste al peso ya fijado por el
documento comercial en `PayableRoundingAmount`; su total a pagar incluye ese
ajuste y la suma de las notas de una devolución completa coincide con el total
de la factura original. El motor fiscal no recalcula el ajuste.
Los productores de importes monetarios por línea —POS, recuperación de pedidos y
dominio de ventas— usan una sola regla canónica: dos decimales con
`MidpointRounding.ToEven`, expuesta por `MonetaryRounding.RoundLineAmount`. El
verificador fiscal no reconstruye cada línea a partir de cantidad y precio: valida su
estructura y concilia los totales congelados del documento contra la suma de sus
detalles y resúmenes tributarios. El checkout online ejecuta esa misma validación
completa antes de confirmar su transacción. Si falla, revierte numeración, recibo,
documento, cambio de borrador y vínculo con el pedido; no conserva un conflicto ni
un recibo transitorio y la operación queda disponible para un intento nuevo. Un
`FiscalIntegrityConflict` durable sólo corresponde a una venta que POS Edge ya
emitió localmente y posteriormente sincronizó: en ese caso el documento fiscal ya
existe fuera de la transacción del servidor y se conserva para recuperación explícita.

La prueba SQL modifica nombres maestros después de recibir la venta y demuestra que el UBL conserva los datos históricos. Si falta un dato obligatorio, el proceso pasa a `MissingMandatoryFiscalData`; el servidor no inventa ni corrige silenciosamente la factura emitida.

La proyección DIAN del adquirente normaliza `NIT` al identificador compacto del
maestro y deriva su dígito de verificación con `ColombianNit`; no confía en un DV
manual posiblemente desactualizado. La generación vuelve a aplicar la misma regla
sobre el snapshot para proteger reintentos y documentos históricos, sin cambiar la
identificación, los importes, el CUFE ni la numeración.

La antigua responsabilidad de `SalidaDeMercanciaFolio` no se migra. No hace falta una tabla paralela de folio: `SalesDocuments` conserva los datos comerciales de la factura; `FiscalDocuments` es la raíz común para factura y nota crédito; `FiscalSnapshots` y `SalesReturnFiscalSnapshots` conservan los snapshots exactos; `FiscalDocumentProcesses` conserva la evolución fiscal; `FiscalArtifacts` conserva XML, ZIP y respuestas.

Las devoluciones procesadas generan una nota crédito que referencia el número y CUFE originales. Su CUDE se calcula durante la generación fiscal, se persiste una sola vez y se usa sin renumerar en todos los reintentos. Facturas y notas crédito comparten workers, leases, artefactos, intentos y estados, pero conservan snapshots tipados distintos.

Una factura de venta duplicada que DIAN ya aceptó, pero que nunca tuvo efectos
comerciales, se corrige mediante una nota crédito fiscal de anulación total
(`ResponseCode=2`) referenciada a esa factura. La corrección exige que la otra
factura del mismo pedido ya esté procesada, vinculada al pedido y aceptada por
DIAN. Se comprueban ambos snapshots y hashes, el mismo adquirente, líneas e
importes, y la ausencia de trabajo, líneas, pagos, cartera, inventario y asiento
en la duplicada. `fiscal.FiscalSaleCorrections` conserva el vínculo, motivo, numeración
y snapshot inmutable; `FiscalDocuments` y los workers fiscales existentes hacen
la generación, firma, transmisión y correo. La clave única por factura original
vuelve idempotente el comando. La nota no crea una devolución comercial ni toca
inventario, cartera o contabilidad: la factura duplicada tampoco creó esos
efectos. El envío pendiente del correo de esa factura se cancela dentro de la
misma transacción antes de crear la nota.

La credencial de un snapshot fiscal histórico conserva su proveedor y referencia.
En Azure, las altas nuevas se guardan en Key Vault; referencias anteriores
`fiscal://tenant/` se resuelven con el almacén cifrado de SQL usando la llave
del entorno. No se intenta interpretar una referencia de un proveedor con el
otro, ni se cambia la credencial del snapshot para regenerar una nota.

Al regenerar una nota crédito o débito rechazada, la fecha declarada de firma
corresponde a la fecha fiscal congelada en la nota, igual que en facturas y
documentos soporte. La DIAN exige que la fecha de generación y la de firma
coincidan; la fecha de transmisión puede ser posterior. El emisor consulta
primero un resultado incierto y solo regenera tras un rechazo definitivo.
Una excepción de datos históricos se limita a una nota nunca aceptada cuya
fecha de referencia a la factura original fue congelada en UTC por error:
se comprueba la fecha de Colombia del documento original aceptado, se corrige
únicamente ese campo con bloqueo transaccional y se registra el antes y después
en `AuditLogs`. El proceso ordinario ya congela la fecha de Colombia; esta
reparación no autoriza modificar snapshots de documentos aceptados ni se usa
para cambiar importes, identidad o numeración.

Compras y gastos generan documento soporte únicamente cuando la política
inmutable del proveedor lo exige. Una devolución de compra que referencia ese
documento genera una nota de ajuste tipo `95`, con CUDS y referencia al CUDS
original. `FiscalGenerationPolicy` es el único registro de señales operativas que
pueden despertar generación; el coordinador, workers, procesos, artefactos,
intentos y transporte siguen siendo los mismos para factura, notas y documento
soporte.

Factura electrónica y documento soporte comparten el proceso fiscal, firma,
transporte, artefactos e idempotencia, pero no comparten el constructor XML. La
factura continúa en `DianInvoiceUblBuilder`; el documento soporte usa
`DianSupportDocumentUblBuilder` y su contrato propio del anexo 1.1. Ese contrato
congela el código postal DIAN del vendedor, emite la identificación NIT exigida
para la operación con residente, incluye `InvoicePeriod` por línea y conserva
la cantidad base específica del documento soporte. Una corrección de ese perfil
no modifica la estructura UBL de factura de venta.

El documento soporte manual conserva esa misma generación. La aceptación del
comprobante aporta `ManualPurchaseSupportPayload` al snapshot de soporte: bases,
IVA, retenciones, fechas, identidad y proveedor. El worker exige exactamente un
origen de adquisición y valida su identidad; no crea una recepción ni un gasto
para poder emitir. La raíz y el proceso fiscales se insertan mediante el writer
canónico dentro de la aceptación contable, con cupo y serie existentes. La
proyección de líneas UBL se comparte con la adquisición de Gastos, y las
retenciones de gasto, recepción, cargo y soporte manual pasan por la misma
proyección fiscal. Los campos nuevos null se omiten en snapshots nativos para
conservar sus firmas anteriores. El generador de notas 95 admite también
`ManualPurchaseSupportCancellationPayload`, con original y fecha propios,
reutilizando las mismas líneas, CUDS, XSD y firma. Rechaza identidades, ámbitos,
fechas o referencias inconsistentes. La aceptación y captura del soporte manual
se amplían en `accounting-open-vouchers-design.md`, apartado «Anulación de un
soporte manual»: resuelven el original por su CxP y reutilizan este participante,
la numeración y el motor existentes. Su regresión y auditoría están en curso;
las pruebas del generador por sí solas no certifican esa aceptación completa.

El QR de documento soporte conserva el texto detallado del anexo y termina en
la URL de consulta DIAN `.../document/searchqr?documentkey=<CUDS>`. La
autorización fiscal almacena únicamente el endpoint DIAN base, sin query ni
fragmento; el motor agrega `documentkey` exactamente una vez y rechaza cualquier
configuración que incumpla ese contrato. La misma regla aplica a la nota de
ajuste tipo `95`; no altera el contrato QR de factura de venta.

La nota de ajuste tipo `95` usa el `ProfileID` literal del anexo de documento
soporte 1.1 (`DIAN 2.1: Nota de ajuste...`). Para vendedor residente toma del
snapshot fiscal inmutable el mismo código postal DIAN de seis dígitos del
documento soporte original y lo emite en
`AccountingSupplierParty/Party/PhysicalLocation/Address/PostalZone` junto con
municipio, ciudad, departamento y país. La generación rechaza el snapshot si
falta el código; no elimina ese dato del XML ni inventa uno en el reintento.
Este contrato corresponde a las reglas DIAN `NSAD03`, `NSAJ08a` y `NSAJ73`.
La nota de ajuste conserva además la cantidad real de cada línea en
`Price/BaseQuantity`, como exige `NSAV06` del anexo 1.1. No usa la base unitaria
de la nota crédito de venta tipo `91`: esa base se conserva sin cambios. La
proyección no altera cantidades, precios, descuentos, totales ni CUDS; los XML
aceptados permanecen inmutables y una nota rechazada solo se regenera mediante
su reintento explícito y la siguiente versión de artefacto existente.

Una factura de venta solo entra a generación o transmisión fiscal cuando su
procesamiento operativo en `SalesDocuments` está `Completed`. Ambos stores
verifican esta condición al adquirir el lease, incluso si el XML ya estaba
firmado antes de la protección; una venta recibida que acabó en error no se
transmite a DIAN. El store de generación aplica la misma regla al calcular una
reanudación.
El checkout de un borrador procedente de pedido comprueba además el vínculo
`OrderInvoiceLinks` antes de reservar los consecutivos.

Los documentos soporte de una recepción, tanto el principal como los costos
adicionales, sólo pueden adquirir el lease fiscal cuando `GoodsReceipts.Status`
es `Processed`. El observador del procesamiento operativo publica una señal
para el principal y otra por cada costo adicional pendiente, localizado en una
única consulta acotada por recepción. La señal posterior al commit evita que
un XML llegue a la DIAN si falla el procesamiento operativo de la recepción
o su inventario; la contabilización conserva su propio trabajo asíncrono.

La prueba de habilitación de devolución recorre la venta original, devolución parcial, `CreditNote` tipo `91`, concepto de corrección `1`, `ProfileExecutionID=2`, CUDE, firma, `SendTestSetAsync` y `GetStatusZip`. También verifica que el transporte productivo no sea invocado. La activación de producción exige evidencia durable de aceptación del set (`GetStatusZip`, código `2`); la aceptación individual de un documento con código `00` no abre esa puerta.

## Prueba real de nota crédito contra DIAN

El 2026-08-21 se generó con el motor de Auraly la nota crédito `NC260821113748`, referenciada a una factura SETP histórica, validada con XSD, firmada con el certificado fiscal instalado y enviada al endpoint oficial de habilitación. `SendTestSetAsync` entregó el `ZipKey` `b83fccfd-8d1f-469b-8736-b38908b3b754`, por lo que la recepción de ese ZIP por la DIAN quedó comprobada.

`GetStatusZip` devolvió código `2` y señaló que el set existente ya se encontraba aceptado, con `IsValid=false` y sin clave individual. La consulta adicional `GetStatus` por el CUDE de la nota devolvió código `66` (`TrackId no existe`). Por tanto, esta ejecución no se registra como aceptación individual de la nota: el set reutilizado ya estaba cerrado. Para validar una nota crédito nueva debe usarse un `TestSetId` vigente y aún abierto; reutilizar un set aceptado sólo prueba recepción del ZIP y el estado global previo del set.

## Impuestos y pagos

La reserva DIAN renueva el cupo configurado en cada corte mensual de una empresa activa. El saldo se calcula desde la fecha de alta de la suscripción y su día de ancla, sin depender del período pagado. El motor fiscal retoma documentos `BlockedByQuota` con la función de recuperación existente, en lotes de hasta 32. El consumidor bloquea el trabajo y reserva cupo antes de generar. Los documentos ya procesados conservan su instantánea, numeración y efectos operativos.

`SalesDocumentLines` conserva el impuesto de cada línea. Reporting agrupa la instantánea comercial por código y tarifa en `reporting.SalesReportTaxFacts`; DIAN y contabilidad consumen sus snapshots o documentos fuente inmutables. No existe una segunda tabla tributaria operacional y esa proyección no se replica en SQLite.

`SalesPayments` conserva los recaudos operativos de la venta; su clave `(DocumentId, PaymentNumber)` impide duplicados. El importe financiado original y su vencimiento pertenecen a `SalesDocuments.CreditAmount/CreditDueDate`. La representación de un documento ya emitido no reconstruye esos datos desde tablas operativas: `SalesInvoicePresentationMapper` los proyecta desde el snapshot inmutable de aceptación guardado en `DocumentProcessingPayloads`. Los cobros posteriores de cartera no alteran la distribución original de la factura.

## Idempotencia y recuperación

- Venta: unicidad por `BusinessId + DocumentId`, clave idempotente y numeración fiscal.
- Generación: lease con `UPDLOCK`, `READPAST`, `ROWLOCK` y `RowVersion`.
- Artefactos: un tipo/versión por documento; SHA-256 persistido. Una corrección
  manual de un documento `DianRejected` conserva el `DocumentId`, número fiscal,
  CUFE y snapshot comercial, regenera XML, firma y ZIP en la siguiente versión y
  conserva los artefactos y el intento rechazado como historial. La nueva firma
  conserva la fecha/hora fiscal original para cumplir `FAD09e`; el instante real
  de regeneración permanece separado en `GeneratedAt` y en la versión del artefacto.
- Envío: intento y solicitud sanitizada se guardan antes de llamar a DIAN.
- ZIP: se genera una vez de forma determinística y se reutiliza.
- Entrega al adquirente: después de `DianAccepted`, el contenedor electrónico
  incluye el `AttachedDocument` XML firmado y la representación gráfica PDF del
  mismo snapshot inmutable de emisión. El `AttachedDocument` firmado se conserva
  como artefacto fiscal; el PDF se genera en memoria al preparar cada entrega, se
  adjunta al ZIP y se descarta. No se persisten nuevas representaciones PDF ni se
  usa el XML firmado para reconstruir la factura (la nota crédito usa su XML
  firmado e inmutable, como se detalla abajo). Un reintento reutiliza el snapshot y los
  XML persistidos, no repite una llamada a DIAN. El ZIP sigue limitado a 2 MB. Esta regla
  implementa el artículo 35 de la Resolución DIAN 000165 de 2023.
- El único consumidor del outbox de correo es `PlatformEmailOutboxHostedService`.
  El envío requiere `Auraly:Email:DeliveryEnabled=true` explícito y un
  ambiente distinto de Development. En DEV la infraestructura declara `false`:
  no reclama ni envía mensajes aunque haya credencial, y los pendientes
  permanecen en el outbox. El pipeline de API fija y verifica `false` en DEV y
  `true` en producción al publicar cada release; la infraestructura también
  declara esos valores para despliegues completos. Producción envía desde el
  único dominio propio verificado `mail.auralyapp.co`; DEV no conserva dominio
  vinculado ni remitente y mantiene el envío deshabilitado.
- El consumidor considera definitivos los rechazos de destinatario suprimido,
  dominio inexistente, buzón inválido, dirección rechazada y dominio reservado:
  conserva el error en el outbox sin repetir el envío a ese destinatario.
  Las fallas temporales conservan el reintento existente. Una recuperación de
  contraseña que ya expiró se cierra sin enviarse. `ProcessedAt` y el actual
  `FiscalDocuments.DeliveredAt` se fijan cuando ACS acepta el envío; no son
  confirmación de recepción del buzón. La entrega y los rebotes posteriores
  requieren los informes de entrega de ACS. En producción, el recurso ACS
  envía las categorías `EmailSendMailOperational` y
  `EmailStatusUpdateOperational` al workspace existente para poder investigar
  los rechazos posteriores al envío sin registrar contenido ni adjuntos.
- Las notas crédito de devoluciones procesadas entran al mismo outbox
  `FiscalInvoiceDelivery` dentro de la transacción de aceptación DIAN y usan
  `DeliveryOutboxMessageId` para impedir entregas duplicadas. El destinatario
  sale del cliente de la devolución, con aislamiento por `BusinessId` y tenant.
  El mismo consumidor firma y conserva el `AttachedDocument` que contiene el
  XML de la nota y la respuesta DIAN; adjunta en el ZIP una representación
  Carta v3 en PDF. Para la nota, la proyección de esa carta lee el XML fiscal
  firmado e inmutable: muestra número, CUDE, factura original, motivo y todas
  las líneas devueltas. No presenta medios de pago ni un nuevo saldo a pagar.
  La nota no se envía antes de `DianAccepted`; DEV conserva el bloqueo de
  entrega real y producción conserva el motor activo.
- La representación enviada por correo reutiliza `sales-invoice` Carta v3 de
  `HalfLetterDocumentRenderer`. `SalesInvoicePresentationMapper` adapta el snapshot
  inmutable al contrato de presentación y `DianInvoicePdfRenderer` convierte ese
  HTML mediante Chromium fijado por Microsoft.Playwright. No existe una segunda
  plantilla de correo. La sustitución
  del diseño anterior y la corrección de v3 fueron solicitadas expresamente.
  Los PDF históricos ya persistidos no se eliminan, pero la entrega ya no los lee
  ni crea otros.
- Por solicitud expresa, las representaciones impresas y el PDF omiten el bloque
  de forma de pago, plazo y vencimiento del encabezado. Los datos fiscales de pago
  se conservan en el XML; los medios y sus importes se mantienen en el detalle
  inferior existente. El código fiscal del XML no se convierte en un pago por el
  total. `SalesInvoicePresentationMapper` es una función pura y única para POS
  online, POS Edge, historial y representación fiscal: conserva los recaudos,
  ajustes de redondeo, crédito original y vencimiento congelados en el snapshot.
  No consulta tablas, no revalida la venta y no bloquea correo o reimpresión por
  una segunda regla comercial. La validación pertenece exclusivamente a la
  aceptación de la venta. La reimpresión toma esa proyección y aplica el formato
  configurado de la impresora; no consume ni requiere el PDF fiscal. La consulta
  de entrega trae el snapshot en el mismo resultado acotado y conserva temporalmente
  las columnas anteriores al final del contrato para compatibilidad durante el
  despliegue ordenado base de datos → API.
- Carta v3 pagina filas completas y repite identificación, CUFE, QR y encabezado
  de tabla. El adaptador PDF usa contexto aislado por documento y bloquea peticiones
  de red; no modifica el XML ni recalcula precios/impuestos. La conversión tiene
  timeout observable; un fallo conserva el reintento del outbox existente.
  Presupuesto de aceptación local: hasta 5 s para una factura corta y 20 s para
  1.000 líneas, sin builds concurrentes. El ZIP mantiene su límite de 2 MB.
- El despliegue API incluye el driver Playwright Linux y `start-api.sh`; el arranque
  instala la revisión fijada de Chromium y sus bibliotecas del sistema, con caché
  de navegador bajo `/home`. Antes de iniciar la API verifica una conversión PDF real
  sin datos comerciales; si el runtime falla, el despliegue falla visiblemente.
  No se descargan binarios durante el envío de facturas.
  CI prueba el PDF en Windows y Linux. Se despliega primero el procedimiento de
  consulta y después la API; sus columnas agregadas son compatibles con la API
  anterior. Rollback a un paquete anterior sin script conserva el arranque dotnet.
- El QR conserva el contenido fiscal del anexo técnico 1.9, sección 11.7, incluido
  el enlace de consulta cuyo `documentkey` es el CUFE. Decodificar una imagen digital
  no certifica la lectura del papel ni que la cámara abra directamente texto mixto.
  Referencias: [Resolución 227 de 2025, art. 1.5.1.2.2.1](https://normograma.dian.gov.co/dian/compilacion/docs/resolucion_dian_0227_2025.htm),
  [anexo 1.9](https://www.dian.gov.co/impuestos/factura-electronica/Documents/Anexo-Tecnico-Factura-Electronica-de-Venta-vr-1-9.pdf)
  y [Concepto DIAN 4232 de 2024](https://normograma.dian.gov.co/dian/compilacion/docs/oficio_dian_4232_2024.htm).
- Resultado: aceptación/rechazo publica un solo evento de outbox.
- Rechazo DIAN: el reintento autorizado vuelve a `PendingGeneration`, elimina la
  clave de seguimiento terminal anterior y normaliza únicamente la proyección UBL
  exigida por el anexo (por ejemplo, códigos DIAN y grupos obligatorios). No vuelve
  a ejecutar checkout, inventario, pago ni contabilidad y no consume consecutivo.
- Conflicto de integridad: una repetición del mismo payload puede revalidar el
  snapshot inmutable después de corregir el verificador. Si ahora es válido,
  reserva cupo una sola vez, crea el job y payload durables faltantes y continúa
  por el procesador canónico; conserva `DocumentId`, número, CUFE e idempotencia.
- Los descuentos capturados por línea se informan en
  `InvoiceLine/AllowanceCharge`, incluido `MultiplierFactorNumeric`. Como ya
  están incorporados en el `LineExtensionAmount` neto de cada línea, no se
  vuelven a publicar como un descuento global en
  `LegalMonetaryTotal/AllowanceTotalAmount`. El encabezado se deriva de las
  mismas líneas proyectadas y `PayableAmount` reconcilia como valor neto más
  tributos y ajuste al peso. Esta representación evita mezclar descuentos de
  línea y de documento en las reglas DIAN FAU02, FAU06, FAU08 y FAU14.
- Los importes UBL conservan entre dos y seis decimales permitidos por el anexo.
  Esto es especialmente necesario en documentos soporte provenientes de una
  recepción de compra que congela bases a cuatro decimales: las líneas y los
  resúmenes tributarios se construyen desde la misma proyección fiscal en memoria
  y el builder sólo la serializa; no recalcula ni redondea independientemente el
  XML.
- Timeout con `TrackId`: pasa a consulta, no crea otro documento.
- Timeout ambiguo sin `TrackId`: queda `PendingDianResult` para intervención/consulta; la retransmisión automática queda bloqueada.
- POS: el cursor solo avanza después de persistir la página; reiniciar no pierde venta, estado ni outbox.

## Activación y numeración por sede

La configuración fiscal visible se concentra en un solo onboarding. Razón social, NIT, responsabilidad fiscal y dirección provienen del perfil legal; el usuario sólo entrega `SoftwareId`, `TestSetId`, PIN y certificado PFX/P12. Cuando el perfil corresponde a una persona natural y no conserva un dígito de verificación separado, el onboarding lo deriva con la regla canónica del NIT colombiano y lo congela en el snapshot fiscal; no altera el tipo de persona ni inventa otra identidad legal. Por decisión de producto del 2026-09-02, el onboarding acepta un PFX/P12 que pueda abrirse con la contraseña suministrada, contenga exactamente una clave privada, esté vigente, identifique exactamente el NIT normalizado del perfil legal —con o sin el dígito de verificación que algunos certificados concatenan— y complete una firma criptográfica de prueba. El adaptador admite además contenedores heredados protegidos con RC2 que proveedores de certificados todavía entregan: los abre mediante el lector PKCS#12 administrado y los normaliza inmediatamente a un PKCS#12 moderno antes del almacenamiento; RC2 nunca se conserva como formato interno. No bloquea la carga por emisor, cadena de confianza ni extensión declarada de uso; la DIAN conserva la autoridad final para aceptar o rechazar el certificado al procesar documentos. El riesgo residual de no validar la cadena se mitiga al exigir identidad, vigencia, posesión efectiva de la clave privada, almacenamiento protegido y la respuesta explícita de DIAN. Esta política sólo debe endurecerse mediante una decisión de producto posterior acompañada de una prueba con certificados reales de los proveedores admitidos.

Después de que el motor registra la aceptación del set de habilitación, Auraly usa `GetNumberingRange` contra producción. Las resoluciones devueltas forman un pool por tenant y conservan su clave técnica cifrada. La activación exige seleccionar una resolución libre para la sede activa. La reserva y la creación de emisor, autorización, series y cursores productivos ocurren en una sola transacción con bloqueo SQL, por lo que dos sedes no pueden tomar la misma resolución. Una asignación activa no se traslada desde la interfaz; una corrección excepcional debe tratarse como operación administrativa auditada y sólo antes de emitir documentos.

El onboarding contiene una configuración independiente para documento soporte.
La respuesta de `GetNumberingRange` no informa el tipo documental y puede omitir
la modalidad de soporte, por lo que sus resultados se reservan para el flujo de
factura. La sección de soporte captura la resolución oficial 1876 y exige
confirmación explícita de la modalidad; no clasifica por prefijos ni presenta
rangos de factura. La activación valida inicio y fin de vigencia, crea una
`FiscalAuthorization` sin clave técnica de factura, una
`FiscalSeries(DocumentType = SupportDocument)` y cursor propios; nunca comparte
el consecutivo de `SalesInvoice`.

El onboarding presenta los ambientes como una progresión, no como un interruptor reversible. El asistente entrega directamente al motor fiscal un snapshot técnico tipado: factura usa `DianInvoiceUblBuilder` y documento soporte usa `DianSupportDocumentUblBuilder`; ambos reutilizan `FiscalDocuments`, `FiscalDocumentProcesses`, firma, workers, artefactos y transporte canónicos. No crea una venta, recepción o gasto y, por tanto, no genera líneas comerciales, pagos, cartera, movimientos de inventario o sesión, outbox comercial, trabajos contables ni proyecciones de analítica. La factura de habilitación aprovisiona de forma idempotente la numeración pública estándar `SETP`; documento soporte usa la resolución de soporte ya asignada a la sede y conserva su consecutivo en el cursor canónico. El `TestSetId` se resuelve por tenant, negocio y familia al iniciar el comando y se congela en ese proceso para que sus reintentos y `GetStatusZip` consulten el mismo set; los documentos productivos conservan `TestSetId = null`. Al activar producción se desactivan las autorizaciones y series de factura de prueba, de modo que nunca compitan con la numeración productiva. La aceptación se calcula de forma independiente para factura y documento soporte.

El POS ya no captura resolución, prefijo, rango ni consecutivo inicial. Únicamente consume la configuración activa y bloquea la factura electrónica mientras la sede no haya completado la activación.

## Seguridad y despliegue

En Azure, cada ambiente crea un Key Vault con RBAC, soft delete y purge protection. La identidad administrada del App Service importa un certificado distinto por tenant/sede y guarda el PIN en un secreto separado. SQL sólo conserva referencias opacas, thumbprint y vigencia. El PFX, su contraseña, el PIN y la clave privada nunca vuelven al navegador ni llegan al POS.

En desarrollo local se usa el mismo contrato respaldado por SQL Server con AES-GCM y una clave de protección de 256 bits configurada fuera del repositorio. Se guarda el PFX reexportado sin contraseña, incluida su cadena, dentro del sobre cifrado. El proveedor heredado de almacén Windows/variables de entorno sólo queda como compatibilidad para configuraciones antiguas.

## Límites todavía abiertos

Las pruebas automáticas usan clientes/transportes determinísticos a nivel de contrato y SQL Server real. La integración real sólo puede declararse aceptada para una sede cuando DIAN responda usando sus credenciales válidas; compilar o ejecutar dobles de prueba no sustituye esa aceptación externa.

La identidad comercial vigente pertenece al módulo canónico de `Parties` y sus
roles/establecimientos. La generación fiscal conserva la identidad histórica
del snapshot; una corrección del maestro no reescribe documentos ya emitidos.
