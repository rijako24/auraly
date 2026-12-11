# Diseño canónico de precios para Auraly POS

Fecha: 2026-07-28

## Modelo

`ProductPrices` contiene exclusivamente el precio base vendible de un producto
en un negocio:

```text
ProductPriceId
BusinessId
ProductId
SalePrice
CurrencyCode
EffectiveFrom
EffectiveTo
IsActive
RowVersion
auditoría
```

No contiene tenant, lista, canal, costo ni inventario. La publicación vendible
exige un precio base vigente.

Las listas (`PriceLists`, `PriceListItems`) pertenecen al negocio. La definición
de un canal (`PriceChannels`, `PriceChannelItems`, `PriceChannelExclusions`)
pertenece al tenant y aplica en todas sus sedes. La sede seleccionada aporta
su precio base.
La vigencia del canal se configura únicamente en su asignación al cliente
mediante `CustomerPricingSettings`; los precios por producto y cantidad no
tienen un rango de vigencia propio.

Un canal se calcula mediante `PriceChannelResolver`, compartido por servidor y
POS Edge. La caja recibe la definición y únicamente los tramos configurados; no
recibe una matriz materializada canal por producto. Los insumos del producto
para estrategias de costo o margen forman parte de su única fila de catálogo
local y no se exponen en la UI de caja.

## Resolución

Entrada:

- `BusinessId`, `ProductId`, `CustomerId?`;
- cantidad, instante, moneda y versión de catálogo;
- contexto de promoción;
- precio manual autorizado opcional.

Salida:

- precio base y resuelto;
- origen `Base`, `PriceList`, `PriceChannel`, `Promotion` o `ManualOverride`;
- IDs de lista, canal, regla o promoción aplicados;
- versión, vigencia y razón técnica.

Algoritmo:

1. Obtener el precio base vigente por negocio y producto.
2. Si el cliente tiene lista vigente, escoger el detalle con mayor
   cantidad mínima que no supere la cantidad. Si no existe, usar base.
3. En otro caso, si tiene canal vigente y no existe exclusión por producto,
   marca o categoría —incluido cualquier ancestro del nodo asignado al
   producto—, usar el precio resuelto del canal. La UI denomina área, línea,
   grupo y subgrupo a las profundidades 0 a 3 de esa única jerarquía. Para
   precios por cantidad se escoge la mayor cantidad mínima aplicable. Si falta
   o existe una exclusión, usar base.
4. Sin asignación, usar base.
5. Evaluar todas las promociones activas en orden determinista. Promociones que
   afectan líneas distintas se aplican independientemente. En una misma línea
   solo se acumulan cuando todas las involucradas son combinables.
6. Si el tenant permite combinar promoción y canal, calcular la promoción sobre
   el precio de canal; si no lo permite, una promoción aplicable se calcula
   sobre el público y reemplaza al canal para esa línea.
7. Aplicar precio manual autorizado, si existe.
8. Aplicar descuento manual autorizado y calcular impuestos/totales.

Lista y canal nunca se combinan. La ausencia de especial nunca bloquea la venta.

## Cambio de cliente, cantidad y catálogo

- Cambiar cliente vuelve a resolver las líneas abiertas sin precio manual
  congelado y conserva un resumen de origen anterior/nuevo.
- Cambiar cantidad reevalúa escalas y disponibilidad cuando la bodega bloquea
  negativos.
- Un delta de precios no repricia silenciosamente una línea ya capturada.
- Un documento confirmado conserva su fotografía de precio e impuestos, con
  descuento total y descuento promocional separados hasta `SalesDocumentLines`.

## Propietario de la resolución online

`PriceChannelResolver` es el único motor de fórmulas de canal para los flujos
online de POS, búsqueda/captura de pedidos y POS Edge. La composición
promocional pertenece a `PromotionPriceResolver`, función pura llamada por
búsqueda, captura y recálculo online y por POS Edge. Los adaptadores y
procedimientos SQL solo cargan precio público, configuración de canal,
clasificación, disponibilidad y promociones; no contienen reglas de precedencia
ni fórmulas duplicadas.

Si el cliente no tiene una asignación vigente, el canal está inactivo, el
producto está excluido o no existe una escala aplicable, el resolvedor retorna
el precio público vigente. La ausencia de precio especial nunca bloquea la
venta.

## Proyección local

SQLite contiene:

- precios base del negocio;
- listas, detalles y vigencias;
- definiciones de canales;
- tramos por cantidad solo para los productos configurados en cada canal;
- exclusiones por producto, marca o categoría, evaluadas por el resolvedor;
- clientes mínimos y su asignación excluyente;
- configuración de combinación del tenant y promociones activas;
- alcance de promociones ya filtrado por tenant y por sede
  (`PromotionBusinessScopes` o todas las sedes);
- versiones y tombstones.

No contiene proveedores, inventario de otros negocios ni datos de otros tenants.
Los insumos de costo estrictamente necesarios para resolver una estrategia
forman parte del catálogo local protegido y no se presentan al cajero. La
aplicación de un delta y el avance del cursor son una única transacción.


## Selección colectiva de sincronización de precios por cantidad (2026-11-17)

La vista presenta «Sincronizar precio · marcar todos» y una casilla por fila para excluir tramos individuales.
Es una selección colectiva de `PriceChannelItems.AutoUpdatePrice`, no otra regla
ni una propiedad persistida del canal. El estado mixto conserva configuraciones
existentes hasta que el usuario marque o desmarque todos y guarde. Puede cambiar después filas concretas; las excepciones prevalecen sobre marcar todos dentro del mismo guardado. Los productos
agregados desde esa vista heredan la selección colectiva guardada; un canal vacío
no tiene una política de sincronización independiente de sus productos.

El comando de configuración existente aplica el cambio por conjunto sobre los
tramos activos de ese canal y tenant. Requiere el mismo permiso en todas sus
sedes y rechaza habilitar tramos sin margen. No modifica importes, márgenes,
tramos históricos ni el esquema; omitir la selección conserva los flags existentes.
La respuesta confirma la selección aplicada y la UI actualiza su único cache,
sin un GET posterior por producto ni un comando por fila. Las excepciones
individuales se acotan a 500 por guardado; marcar todos se aplica directamente
al conjunto del canal sin ese límite. Ambas selecciones se validan antes de
escribir. Agregar/retirar una
condición conserva su contrato de acknowledgement: una sola invalidación por
sede recarga una vez el detalle normalizado por servidor y su conteo del canal.
Las consultas de detalle se activan solo para el canal abierto o su editor y su
clave incluye sede, que determina el costo mostrado.

`SqlPricingStore.RefreshAutomaticChannelPricesAsync` sigue siendo el propietario
existente del recálculo dentro de la publicación. Preparar costos o recibir una
compra no modifica el precio vendible. Publicar carga por lote únicamente los
productos publicados y sus tramos activos habilitados; conserva el margen de
cada tramo y usa el costo publicado más impuestos mediante `PriceMargin`.
Persistencia, auditoría y señal de configuración a todas las sedes permanecen en
la transacción existente; un fallo revierte el lote completo. Los tramos no
habilitados conservan su importe y las ventas ya confirmadas no se recalculan.

Presupuesto: marcar todos en el editor no hace I/O; guardar hace una petición
al endpoint existente y un UPDATE por conjunto dentro de su comando SQL, sin
viajes por tramo ni nuevo refetch. La publicación mantiene sus dos viajes de
carga/escritura de canales, independientes del número de productos del lote.
La regresión dirigida cubre mezcla inicial, marcar/desmarcar, margen/precio
conservados al preparar, recálculo al publicar, otro canal fijo, excepciones por tramo, destinos ajenos rechazados, permisos y replay.
Rollback: revertir la vista y el parámetro opcional no requiere migrar datos;
los flags conservan el formato y significado anteriores. No despliega producción.

Verificación del 20-11-2026: el CI completo `44744887292` registró un HTTP 400
al crear el segundo canal del caso de selección colectiva; los otros 1.199
casos de integración pasaron. El mismo caso aislado y los 15 casos relacionados
de `PricingVerticalSliceTests` pasaron posteriormente en una base local nueva.
La prueba de creación conserva ahora el cuerpo de la respuesta en su fallo,
sin cambiar el criterio de éxito ni el comportamiento del endpoint. Estos
resultados no demuestran la causa de aquel 400 ni una corrección funcional:
se conserva el fallo original y se ejecuta la comprobación dirigida en CI.

## Canales por sede y escalas en Productos

La versión RC80 está desplegada en DEV. Los 21 canales por cantidad que tenía el tenant `@auraly` se asignaron al grupo compartido AURALY y Tienda. Bar y Restaurante y bar conservan precios propios. La migración conserva las identidades de canal, las asignaciones a clientes y las escalas vigentes. Un canal de alcance ambiguo que no tenga una decisión comercial registrada bloquea la migración.

### Alcance comercial

El canal conserva una identidad por empresa. Sus escalas conservan un único importe por canal, producto, moneda y cantidad mínima vigente. La sede superior de Productos es el contexto de la operación. La asignación vigente del cliente sigue siendo única. Si el canal asignado queda fuera de alcance, el resolvedor continúa con el precio base y las reglas de promociones, exclusiones y precios manuales vigentes.

| Modo | Alcance permitido | Efecto de publicar un costo |
|---|---|---|
| Precio por cantidad | Una sede activa con precios propios o el grupo completo de sedes activas de la empresa con `SharesProductPrices`. | Recalcular una sola vez las escalas sincronizadas de los productos publicados en ese ámbito. Las escalas fijas conservan su importe. |
| Demás estrategias | Todas las sedes, incluidas futuras, o una selección explícita no vacía. | El motor comercial resuelve la fórmula vigente al tomar la venta o el pedido, con los datos del producto que correspondan a esa operación. |

### Persistencia, permisos y concurrencia

- **Pricing posee el alcance.** Extender `dbo.PriceChannels` con el tipo de alcance y una relación canal–sede para las selecciones explícitas. Para sede propia, `IndependentBusinessId` identifica la única sede y su clave foránea compuesta exige que pertenezca al tenant del canal. Para el grupo compartido, derivar sus integrantes desde `Businesses.SharesProductPrices`. Para todas las sedes, derivarlas de la empresa. Indexar la relación por canal y por sede, con unicidad y claves que impidan cruces de tenant. Mantener los importes en `PriceChannelItems`.
- Concentrar la definición de sedes efectivas en una proyección SQL reutilizable y consultable por conjuntos, partiendo del tenant y de la sede o canales solicitados. Usarla para administración, selección comercial, publicación, reportes y sincronización. El servidor valida el tipo de estrategia, el alcance y las versiones dentro de la transacción. El permiso existente `pricing.segments.manage` se comprueba sobre todas las sedes afectadas, incluyendo las retiradas. Editar solo datos del producto requiere sus permisos habituales.
- Cambiar el modo de un canal, desactivar una sede o modificar su política de precios exige calcular el impacto previo y comprobarlo otra vez al guardar. Mostrar al administrador los canales que ganarían o perderían sedes. Si la nueva configuración deja un canal activo por cantidad sin ámbito válido, resolver su alcance antes de confirmar. Una sede que sale del grupo pierde el beneficio; trasladarlo a una sede independiente requiere una decisión comercial explícita.
- Usar la versión de canal existente y la identidad de la escala vigente como precondiciones. Incluir control de versión sobre los atributos mutables de la escala, incluida sincronización. Un conflicto devuelve la fila y el estado vigente para que el usuario decida. Ambas pantallas usan el mismo control. Un cambio de sede con el editor abierto no puede dirigir el borrador a otro ámbito.

### Un guardado del producto

1. Extender el POST/PUT de `CatalogApi` y `SaveProductRequest` con cambios opcionales de escalas y la identidad estable de la operación. Omitir la sección conserva las escalas, también para clientes antiguos. El cliente envía únicamente altas, modificaciones y retiros explícitos, el campo que el usuario editó (precio o margen), sincronización y las versiones leídas. Una fila calculada solo como vista previa no se envía como modificación.
2. Usar la conexión y transacción existente en `SqlCatalogStore.SaveAsync`. Pasar el producto ya identificado y el lote al propietario de mantenimiento de canales **antes del commit**. Extraer de `PriceSegmentsApi` la normalización y escritura que hoy coordina para invocarlas también desde Catálogo. Extender las operaciones de persistencia existentes (`PriceSegmentCreate`, `PriceSegmentItemSave`, configuración de canal) para procesar el lote por conjuntos. No hacer una llamada HTTP a Canales por fila ni reenviar nombre, estrategia o exclusiones de canales existentes al editar sus escalas. Mantener las transacciones de edición del canal y del producto como entradas al mismo writer.
3. **Creación desde el combo.** «Crear canal» crea un borrador de canal por cantidad con el ámbito de la sede activa. Varias filas pueden referirse al mismo canal pendiente. Comprobar nombre normalizado, empresa, estrategia, actividad y alcance bajo concurrencia. Reutilizar una coincidencia única compatible y autorizada; ante ambigüedad, devolver conflicto. La restricción actual hace único el código, no el nombre. Perfilar duplicados históricos antes de introducir cualquier restricción de nombres. Eliminar todas las filas de un canal pendiente descarta su alta. Eliminar la última escala de un canal existente conserva el canal.
4. Registrar resultado e idempotencia en la misma transacción que las escrituras y las señales durables. Un reintento con la misma clave y contenido devuelve el resultado original; si el contenido difiere, devuelve conflicto. El fallo de cualquier fila revierte las escrituras del producto, de los canales y de sus escalas. Entregar al cliente las filas y versiones guardadas. Una edición ajena a escalas no debe reescribirlas ni disparar su sincronización.

### Precio efectivo y presentación

Para calcular una escala nueva de un compuesto se usa el costo que el motor de composición ya calculó para la receta vigente. Una presentación vinculada aplica su factor al costo de ese producto padre. El cambio de receta por sí solo no modifica el importe de una escala existente. Su recálculo automático sigue ocurriendo al publicar. En un producto con costo manual, el costo preparado para una publicación futura se muestra aparte del costo vigente.

- `product-create-workspace.tsx`, la edición en `dashboard/products/page.tsx` y `price-segments-manager.tsx` reutilizan los campos de escala y el cálculo de vista previa. En Productos, consultar únicamente escalas del producto y opciones autorizadas de tipo cantidad para la sede. Una lectura por conjunto, independiente del número de canales. En móvil, fila en dos líneas. Una fila vacía se ignora; una fila parcial identifica el campo faltante y bloquea el guardado completo.
- Para cambios explícitos, el servidor normaliza con `PriceMargin`, costo e IVA vigentes y precisión decimal del canal. Con margen introducido se calcula el precio; con precio introducido se calcula el margen. Sin costo positivo se admite únicamente precio fijo válido. Con un producto nuevo, usar su base inicial efectiva según el flujo de creación vigente. Si aún requiere primera publicación, la escala guardada no hace vendible el producto por sí sola.
- Cuando cambia el precio de venta, el costo base o el margen efectivo de una preparación pendiente, Ver y Editar muestran «Pendiente de publicar» junto al precio preparado y, debajo, el costo base vigente, el margen vigente y el precio vigente con IVA, en ese orden. Al publicar, descartar o coincidir ambas versiones se oculta el aviso. Editar distingue además el precio publicado del borrador local sin guardar. En las escalas existentes, borrar el margen restaura el precio guardado de ese canal y vuelve a la edición por precio. Introducir cero calcula el precio con margen de 0 % e incluye el IVA. Cambiar el canal de una fila retira su versión original y agrega el nuevo destino en la misma operación de guardado del producto.
- Si en una sola edición cambia el costo preparado y se escribe una escala, mostrar «Al guardar» con base vigente y, cuando haya diferencia en una escala sincronizada, «Al publicar» con base preparada. Un precio escrito es el importe explícito al guardar. La siguiente publicación conserva el margen objetivo del tramo. Por ejemplo, costo vigente 8.000, preparado 8.800, margen introducido 20 % e IVA cero producen 10.000 al guardar y 11.000 al publicar.
- Filtrar por ámbito en `SqlPricingStore.RefreshAutomaticChannelPricesAsync` antes de bloquear los tramos candidatos. Conservar `CommercePriceResolver`, `PriceChannelResolver` y `PromotionPriceResolver` para la resolución comercial. Incluir el alcance en las cargas de búsqueda, captura y recálculo de pedidos y POS, selección de canal manual o heredado en restaurante y reporte de precios por canal. La recuperación de pedidos sigue hidratando la fotografía guardada; las nuevas mutaciones siguen las reglas comerciales actuales.
- En `PosPricingSnapshotGet` devolver canales, tramos y exclusiones efectivos de la sede. Usar el cursor, outbox y reemplazo transaccional existentes en `PosPricingStore.ApplyPricingSnapshotAsync`. Notificar la unión de los destinos anteriores y nuevos al cambiar el alcance. Una caja desconectada conserva su última configuración hasta reconectar. Una venta ya emitida mantiene sus precios al sincronizar. Medir antigüedad del cursor para distinguir una caja pendiente de una que ya aplicó el cambio.

### Migración, verificación y salida

1. Inventario de solo lectura por empresa antes del release: topología de sedes, modos de canal, clientes asignados, escalas automáticas, nombres coincidentes y canales con un alcance histórico que resulte ambiguo. Si la empresa tiene un único ámbito de precios, los canales por cantidad existentes pueden mapearse sin cambiar precios. Una empresa con ámbitos mixtos o varias sedes independientes requiere una decisión por canal. Los otros modos existentes conservan todas las sedes. No elegir como dueña la primera sede ni la última que publicó.
2. Preparar esquema aditivo y scripts de release de ejecución única; ensayar sobre una copia representativa. Conciliar conteos, importes, márgenes, clientes y alcance antes/después. Coordinar el corte de lectores, publicación automática y escritores para que una versión anterior no venda ni publique ignorando el alcance recién habilitado. El inventario, la decisión comercial y el ensayo satisfactorio preceden a la activación.
3. **Presupuesto de aceptación propuesto:** cero peticiones por edición de celda; un guardado HTTP; lecturas y escrituras SQL de escalas por lote con número de viajes independiente de las filas. Con 1 y 500 escalas, medir viajes, tiempo y bloqueos. En búsqueda de POS mantener el único comando SQL por página y comparar p95 con la versión vigente en el mismo equipo y volumen. Investigar una degradación superior al 10 % antes del pase. Verificar planes e índices con varios tenants y canales.
4. **Matriz funcional en SQL real y DEV:** una sede independiente y tres compartidas, otro tenant y un usuario con acceso parcial. Cubrir cambio de ámbito, exclusiones y promociones, canal fijo y automático, precio explícito junto con costo preparado, IVA, cantidades enteras y fraccionarias inmediatamente por debajo, en y sobre el mínimo. Probar el precio en búsqueda y cobro real, Mis rutas, guardar y recuperar pedido, facturación individual y masiva, restaurante, POS conectado y caja enrolada que reconecta después de retirar su sede. Comparar también documentos ya confirmados. Incluir alta y edición desde ambas pantallas, doble envío, dos operadores, rollback ante una fila inválida y cambio concurrente de la política de la sede. Reutilizar `PricingVerticalSliceTests`, `RestaurantPriceChannelTests`, `PriceChannelResolverTests`, `PosPricingStoreTests` y los escenarios de Productos y publicación de precios. Verificar los estados de la grilla en escritorio, tablet y teléfono.
5. **Rollback:** antes de activar escrituras se puede revertir el binario conservando el esquema aditivo y la semántica anterior. Una vez guardados canales limitados por sede, un lector anterior puede ampliar el beneficio comercial. En ese punto mantener el lector que entiende el alcance, detener las escrituras afectadas y corregir hacia adelante, o ejecutar únicamente un rollback de datos y versiones previamente ensayado y conciliado. Exigir evidencia local y de DEV, conciliación y autorización de producción antes del pase.
