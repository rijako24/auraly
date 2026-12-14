# Inventario administrativo y averías

Fecha: 2026-08-09

Actualizado: 2026-08-25

## Extensión gastronómica diseñada

El [diseño de restaurante](restaurant-pos-design.md#9-cancelación-pérdida-y-contabilidad)
define la futura disposición de destrucción/consumo irreversible bajo Damage
y el tratamiento de cancelaciones preparadas antes/después de factura. No está
conectada en esta entrega: el alcance implementado descrito abajo conserva su
modalidad AVE. Implementar esa extensión exige modificar el contrato/processor
canónicos, no simular un retorno de ingredientes ni agregar otro writer.

## Alcance conectado

Esta rebanada extiende el modelo canónico existente; no crea un segundo inventario. `InventoryBalances`, `InventoryMovements`, `InventoryOperations` y el motor ordenado continúan siendo las únicas fuentes operativas.

- Existencias paginadas y filtrables por bodega, producto, código y nombre.
- Kárdex paginado por bodega, producto, documento, movimiento y fechas.
- Historial paginado de conteos, ajustes, traslados, conversiones y averías.
- Costos y valorización visibles solamente con `inventory.costs.read`.
- Avería como documento definitivo `Damage`, numeración Auraly `AVE00-00000001`, línea `DAMAGE` y movimiento `InventoryDamage`.
- La avería retira inventario vendible al costo promedio vigente y mueve la cantidad física a la bodega interna `AVE` con valor contable cero; no edita saldos directamente. La salida valorizada conserva el gasto por avería y la entrada interna evita perder la trazabilidad física sin inflar el activo. `AVE` tiene un grupo de valoración separado: su entrada a costo cero no recalcula el promedio de `VEN`, `PED` ni de las demás bodegas vendibles, incluso si el saldo conjunto es negativo. La salida de origen conserva el promedio vigente.
- El documento se acepta, encola y procesa exactamente una vez; un saldo insuficiente sigue la política común de reintento y dead letter sin adelantar documentos posteriores del mismo negocio.
- Un evento `inventory.operation.processed` se escribe en la outbox del servidor dentro de la misma transacción.

## Contratos HTTP

- `GET /api/commerce/v1/inventory/warehouses`
- `GET /api/commerce/v1/inventory/balances`
- `GET /api/commerce/v1/inventory/movements`
- `GET /api/commerce/v1/inventory/operations`
- `POST /api/commerce/v1/inventory-damages/confirm`
- `GET|POST /api/commerce/v1/inventory/physical-counts`
- `GET /api/commerce/v1/inventory/physical-count-drafts`
- `GET /api/commerce/v1/inventory/physical-counts/{countId}`
- `POST /api/commerce/v1/inventory/physical-counts/{countId}/drafts`
- `PUT /api/commerce/v1/inventory/physical-counts/{countId}/drafts/{draftId}`
- `POST /api/commerce/v1/inventory/physical-counts/{countId}/drafts/{draftId}/discard`
- `POST /api/commerce/v1/inventory/physical-counts/{countId}/reconciliations`
- `GET /api/commerce/v1/inventory/physical-counts/{countId}/reconciliation`
- `POST /api/commerce/v1/inventory/physical-counts/{countId}/reconciliations/{reconciliationId}/drafts`
- `POST /api/commerce/v1/inventory/physical-counts/{countId}/reconciliations/{reconciliationId}/apply`

Todas las consultas usan el Business autenticado y paginación del servidor. El cuerpo no puede cambiar el alcance del usuario.

## Política de bodegas

- Toda bodega activa creada por el negocio está disponible en inventario, conteos, ajustes, traslados y recepciones, aunque no esté marcada para ventas.
- `UseForSales` controla exclusivamente los contextos comerciales que necesitan una bodega de venta, incluido el enrolamiento del POS; no controla la visibilidad administrativa de inventario.
- Las bodegas de sistema (`PED`, `AVE` y las demás internas) no aparecen en ningún selector público y no pueden enviarse manualmente como origen o destino.
- Averías resuelve `AVE` por código y negocio dentro del motor, la usa como destino interno y nunca expone su identificador al cliente.

## Interfaz

Los tipos de documento del kárdex y del historial usan `reference.Options`
(`accounting-document-type`); los movimientos y estados usan los catálogos
`inventory-movement-type` e `inventory-operation-status` de esa misma tabla.
La API devuelve código, etiqueta española, vigencia y orden de las opciones
utilizadas en las bodegas visibles. Los códigos persistidos no cambian.
Los tipos de operación siguen el catálogo `inventory-operation-type` existente.
No quedan diccionarios locales para nombres de documentos, movimientos,
motivos ni estados, ni separación automática de sus códigos en inglés. Una etiqueta ausente produce un error explícito.

En Configuración → Maestros → Motivos se administran solo operaciones de
inventario. La captura no solicita cuenta PUC ni categoría de contrapartida.
La plantilla de la operación aporta la categoría al crear y la edición
conserva la existente. La cuenta se resuelve al contabilizar según la
configuración vigente en la fecha del movimiento. En ajustes, averías y
conversiones se captura el centro en el documento. Las entradas y salidas de
dinero se administran en Contabilidad → Conceptos contables.

El lector de movimientos aplica filtros, orden estable y paginación antes de
enriquecer la página con sus etiquetas. El historial agrega cantidades y valores
de las líneas únicamente para los documentos de la página y por conjunto,
sin subconsultas por documento. Cada lectura conserva un comando SQL, incluido
el conteo; las opciones del kárdex conservan otro recurso propietario. Los dos
catálogos pequeños de Operaciones se cargan solo al abrir esa pestaña mediante
el hook compartido, con caché de cinco minutos y sin polling. El presupuesto
local para dos páginas de kárdex y sus opciones es de dos segundos y tres
comandos SQL; la regresión también cambia una etiqueta y comprueba que filtros
y filas muestran la misma fuente, conservando los permisos de costos.

`/dashboard/inventory` concentra tres contextos estables: Existencias, Kárdex y Operaciones. Operaciones lista y filtra inventarios físicos, ajustes, traslados, conversiones y averías. `Nueva operación` es una acción global que abre la creación y confirmación de salida de cada documento sin convertir cada formulario en una pestaña principal. La entrada de un traslado ya despachado se recupera desde la fila del traslado en `Operaciones > Traslados`; los estados `Dispatched` y `PartiallyReceived` muestran `Confirmar entrada` únicamente con `inventory.transfers.receive`. Esa acción invoca el mismo caso de uso canónico de recepción y no crea otro motor, writer ni documento propietario. Usa los componentes visuales de Auraly, selector de bodega no nativo, búsqueda combinada y estados vacíos/carga. El menú requiere `inventory.read`; confirmar averías requiere `inventory.damages.confirm`.

## Coordinación de inventario físico

El diseño canónico de la siguiente iteración está cerrado en
`docs/implementation/inventory-physical-count-unified-design.md`. Ese diseño
reemplaza la presentación basada en listas por sesiones con alcance, borradores
por usuario y conciliación por producto con resultados `Contados` y `No
contados`.

Un inventario físico se abre sobre un único alcance, sin exigir listas previas al usuario. El alcance parcial permite escoger una parte del catálogo y el general incluye automáticamente todos los productos inventariables activos del negocio. Durante la captura, los avances se presentan como borradores recuperables desde `Operaciones > Inventarios`. La conciliación es una acción separada: selecciona borradores listos, suma por producto su verificación o conteo inicial y sólo muestra `Contados` y `No contados`. `No contados` se calcula contra todos los productos inventariables activos del negocio almacenados en la base de datos, no contra el alcance inicial, y propone cada cantidad en cero.

`InventoryPhysicalCounts`, `InventoryPhysicalCountLists` e `InventoryPhysicalCountLines` son estado de coordinación y captura, no otro libro de inventario. Guardar una sección conciliada crea otro borrador y no afecta saldos. Aplicar `Contados` o `No contados` crea y acepta un documento canónico `StockCount` mediante `InventoryOperationService`; ambas secciones pueden producir documentos independientes. El handler de inventario del motor ordenado es el único que modifica `InventoryBalances`, escribe `InventoryMovements` y completa la coordinación, todo dentro de la misma transacción de procesamiento.

Cada conteo conserva la secuencia procesada en la que se capturó. El cierre suma al valor contado los movimientos posteriores a esa captura antes de confirmar el `StockCount`; por eso una venta, recepción, ajuste o traslado ocurrido mientras otros equipos terminan no se pierde ni se vuelve a contar como diferencia. Un producto puede participar simultáneamente en inventarios físicos activos distintos de la misma bodega; cada borrador conserva versión y secuencia propias, y la conciliación y el documento canónico `StockCount` resuelven la concurrencia al aplicar.

Los permisos se separan por responsabilidad: `inventory.physical-counts.manage` crea sesiones y concilia; `inventory.physical-counts.capture` crea y edita borradores; aplicar también exige `inventory.counts.confirm` porque genera el documento definitivo.

## Numeración y permisos

El proyecto SQL provisiona las series operativas CTI, AJI, TRB, CNV y AVE para negocios que aún no poseen una serie activa. No son prefijos DIAN. Los permisos se asignan al rol Administrator mediante el postdeployment.
## Cierre de la captura operativa

La acción `Inventario > Nueva operación` es el punto de entrada para crear inventarios físicos, ajustes, salidas de traslado, conversiones y averías. La confirmación de entrada se abre desde el traslado pendiente en el historial, porque continúa un documento existente en vez de crear otro. No replica reglas de negocio: ambos momentos del traslado consumen sus casos de uso canónicos y todos los documentos confirmados entran al mismo motor ordenado mediante su señal RabbitMQ. Confirmar persiste encabezado, detalle, payload y trabajo durable en una transacción corta; no escribe `InventoryBalances` ni `InventoryMovements`, que siguen siendo propiedad exclusiva del motor. El presupuesto de aceptación HTTP es inferior a un segundo.

La fecha operativa se genera al confirmar: un borrador abierto otro día conserva sus datos de captura, pero el documento registra el momento real de confirmación. Después de la aceptación, el formulario espera que termine su autoguardado pendiente y que la transacción de IndexedDB confirme antes de cerrar; una escritura tardía no puede restaurar el documento ya enviado. Descartar espera la misma confirmación local. En conteos, el descarte confirma primero la transición versionada del borrador servidor y luego elimina la recuperación local. En todos los formularios, la acción primaria de confirmar o aplicar se ubica al extremo derecho del pie de acciones.

Reglas de teclado comunes a sus grillas:

- Flecha abajo y flecha arriba desplazan la fila activa sin modificar cantidades.
- La celda principal de cada fila es cantidad y conserva el foco durante la edición.
- Enter confirma el valor actual y avanza a la cantidad de la fila siguiente; desde la última línea regresa al buscador.
- Escape regresa al buscador sin borrar el documento.
- Los campos de cantidad usan entrada decimal de texto para impedir que las flechas alteren el número de forma nativa.
- Agregar o eliminar una línea conserva un foco predecible y desplaza la línea activa al área visible.

El selector usa `GET /api/commerce/v1/inventory/products` con paginación del servidor. Incluye productos inventariables activos aunque su saldo sea cero, restringe la bodega al Business autenticado y oculta el costo promedio sin `inventory.costs.read`.

El conteo se ejecuta en dos pasos: preparar congela el saldo base y confirmar registra las cantidades físicas. Después de preparar no se permite alterar la lista de productos. Ajustes admiten cantidad positiva o negativa; el costo explícito solo aplica a entradas. Traslados exigen bodegas distintas. Conversión exige entradas y salidas coherentes con separación o unificación. Averías solo admiten cantidades positivas.
