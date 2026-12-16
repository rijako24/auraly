# Decisión: canales de precios incluidos en el MVP

## Prevalencia

Este documento corrige cualquier especificación anterior que excluya los canales de precios.

La decisión definitiva es:

> Auraly Commerce no migrará las listas de precios heredadas de Xion, pero sí tendrá canales de precios desde el MVP.

Los canales pertenecen al módulo Pricing. No son promociones y no son reglas fiscales.

---

## 1. Hallazgo verificado en Xion

Xion permite:

- asignar canales a sucursales;
- asociarlos con clientes;
- habilitarlos en cajas;
- excluir casa comercial, departamento, sección, familia, subfamilia o producto;
- calcular precios mediante diferentes estrategias;
- conservar el canal aplicado en la línea vendida.

Las estrategias encontradas incluyen:

- porcentaje sobre precio con impuesto incluido;
- porcentaje sobre precio sin impuesto;
- venta al costo;
- porcentaje de pie de factura;
- aplicación por margen;
- último costo;
- costo promedio;
- precio especial.

También aparecen puntos y venta sin IVA. Esos comportamientos no se migran dentro del canal:

- puntos están fuera del MVP;
- un canal no puede suprimir impuestos;
- una exención o exclusión de IVA pertenece a la configuración fiscal del producto, cliente y operación.

---

## 2. Librerías

```text
Auraly.Domain.Pricing
Auraly.Application.Pricing
Auraly.Infrastructure.Pricing
Auraly.Contracts.Pricing
```

Pricing será propietario de:

- precio base;
- canales;
- asignaciones;
- exclusiones;
- cálculo de precio efectivo;
- historial;
- simulación;
- versiones;
- proyección para cajas.

Promotions y Pricing entregan datos al resolvedor comercial canónico. La misma
función pura compone ambos resultados en servidor y POS Edge; ningún adaptador
vuelve a implementar la aritmética.

---

## 3. Modelo

### `PriceChannels`

```text
PriceChannelId
TenantId
Code
Name
Strategy
Value
IsActive
CreatedAt
RowVersion
```

El canal pertenece al tenant y aplica automáticamente en todas sus sedes,
incluidas las que se creen después. `BusinessId` se usa al resolver el precio
base publicado de la venta, no para delimitar el canal.

### Estrategias iniciales

```text
PercentageOverBasePrice
FixedSpecialPrice
MarginOverLatestCost
FixedMarginOverAverageCost
SellAtAverageCost
ProductMarginAdjustment
```

No se debe trasladar una estrategia solo porque existe en Xion. Cada estrategia necesita fórmula, precisión, permisos y pruebas.

`PercentageBelowBasePrice` no es una estrategia independiente: era exactamente
`PercentageOverBasePrice` con el signo invertido. Los datos existentes se normalizan
a esta última para que descuento y aumento tengan un solo propietario y una sola
fórmula.

`ProductMarginAdjustment` se presenta al usuario como **Ajustar margen del
producto**. Suma o resta puntos porcentuales al margen propio de cada producto:
un producto con margen de 20% y ajuste de 10 puntos queda en 30%; con -10 puntos
queda en 10%. El resultado se limita al intervalo válido de 0% a menos de 100%.

Las estrategias derivadas directamente del costo
(`MarginOverLatestCost` y `FixedMarginOverAverageCost`) nunca aceptan un
valor negativo. Durante una actualización, cualquier valor histórico negativo
se normaliza a cero antes de volver a confiar la restricción; así el canal más
conservador vende al costo y nunca por debajo de este.

### Asignaciones

```text
PriceChannelAssignments
  PriceChannelAssignmentId
  PriceChannelId
  AssignmentType
  AssignmentId
  Priority
  IsActive
```

Tipos admitidos:

```text
Business
Branch
Customer
CashRegister
```

### Exclusiones

```text
PriceChannelExclusions
  PriceChannelExclusionId
  PriceChannelId
  ScopeType
  ScopeId
```

Alcances iniciales:

```text
Category
Brand
Product
```

`Category` referencia cualquier nodo de la taxonomía real de Auraly. La interfaz lo presenta según su profundidad como área, línea, grupo o subgrupo. Excluir un nodo excluye los productos clasificados en ese nodo y en todos sus descendientes. `Brand` y `Product` referencian sus maestros canónicos; la selección individual reutiliza el buscador general de productos.

Las exclusiones pertenecen al canal y son independientes de su estrategia. No se guardan como una condición de precio por producto ni se duplican en venta, pedido o POS. El resolutor canónico las evalúa antes de la fórmula del canal; una coincidencia conserva el precio público vigente y el producto continúa vendible.

---

## 4. Resolución del canal

Al iniciar o cambiar cliente, Facturación resuelve el canal aplicable.

Precedencia:

```text
Asignación explícita al cliente
        |
        v
Asignación a la caja
        |
        v
Asignación a la sucursal
        |
        v
Canal predeterminado del negocio
        |
        v
Sin canal: precio base
```

Si existen dos asignaciones con la misma prioridad, la configuración es inválida. No se escoge una al azar.

La caja puede permitir selección manual del canal únicamente con permiso. El usuario no puede usar un canal al que la caja o cliente no tengan acceso.

En la cuenta online de Restaurante y bar, la sede conserva el precio público de mesa. Con `restaurant.price_channels.select` se puede elegir manualmente un canal activo del tenant para esa cuenta. Si se selecciona un cliente con canal vigente en `CustomerPricingSettings`, su canal prevalece y la selección manual queda bloqueada; quitar ese cliente retira el canal que provenía de él. Las incorporaciones vigentes se recalculan por conjunto con `CommercePriceResolver` y se guardan junto con el cambio de cuenta en una sola transacción. Un cobro capturado impide el cambio hasta revertirlo. La factura única recibe el cliente y su sede desde la cuenta, sin modificar el flujo de Venta directa.

---

## 5. Pipeline de precio

El orden determinista será:

```text
1. Obtener precio base vigente
2. Resolver canal
3. Verificar exclusiones por categoría (incluidos descendientes), marca o producto
4. Aplicar fórmula del canal
5. Evaluar todas las promociones activas en orden de prioridad
6. Componer promoción y canal según `Tenants.AllowPromotionChannelCombination`
7. Aplicar descuento manual autorizado
8. Calcular impuestos según perfil fiscal
9. Guardar snapshots y explicación
```

Los impuestos no se eliminan ni cambian por seleccionar un canal.

Cada línea conserva:

```text
BaseUnitPrice
PriceChannelId
PriceChannelVersion
PriceChannelStrategy
ChannelAdjustmentAmount
PromotionAdjustmentAmount
ManualDiscountAmount
TaxProfileId
TaxAmount
FinalUnitPrice
```

Esto permite auditar cómo se llegó al precio final.

---

## 6. Canales derivados del costo

Los canales que calculan desde costo promedio son sensibles.

Reglas:

- solo usuarios autorizados pueden configurarlos;
- el cajero no ve el costo;
- servidor y POS Edge ejecutan el mismo resolvedor puro;
- la caja recibe la definición completa del canal y los insumos de cálculo que
  ya pertenecen a la fila local del catálogo; ninguna pantalla de caja expone
  los costos;
- un costo cero o inexistente bloquea el cálculo o utiliza una política explícita;
- se puede configurar margen mínimo;
- nunca permiten precio negativo;
- ninguna estrategia resuelve un precio inferior al costo promedio vigente;
- `MarginOverLatestCost` calcula margen real sobre el último costo de compra observado; si todavía no existe una recepción usa el costo configurado del producto;
- `MarginOverLatestCost` y `FixedMarginOverAverageCost` no aceptan valores negativos ni márgenes iguales o superiores a 100%;
- los descuentos sobre precio público y los precios escalonados usan como piso el costo base de la sede vigente en Preparar/Cambiar precio;
- cada escala de precio por cantidad puede conservar un margen objetivo y marcar «Actualizar precio»; al publicar un lote de costos/precios, las escalas marcadas se recalculan con el costo base de la sede y se actualizan dentro de la misma transacción del lote. Una falla revierte precios base y canales juntos;
- al agregar un producto a un canal, sus nuevas escalas se preparan en la lista local y se confirman juntas con «Guardar canal». La vista actualiza el campo dependiente al digitar. El guardado usa el cálculo canónico con el costo vigente y acepta solo cantidades positivas y únicas por producto dentro del canal. Un conflicto con una escala existente revierte el guardado completo del canal;
- `ProductMarginAdjustment` permite restar puntos, pero nunca produce un margen menor que 0%;
- el cambio de costo genera un delta de catálogo para las cajas afectadas.

Para operación offline no se materializa la matriz canal por producto. La caja
descarga una sola fila por producto en el catálogo —incluidos los insumos de
costo requeridos por las estrategias autorizadas— y la configuración de canal
por separado. Esos datos permanecen en la base local protegida y no forman parte
de los contratos de presentación del cajero.

---

## 7. Relación con promociones

Un canal define el precio comercial de referencia. Una promoción otorga un beneficio temporal.

Ejemplo:

```text
Precio base:                 $100.000
Canal mayorista -10%:         $90.000
Promoción adicional -5%:      $85.500
```

`Promotion.IsCombinable` controla exclusivamente el solapamiento entre
promociones sobre una misma línea. Dos promociones no combinables sí pueden
aplicarse en la misma venta cuando afectan líneas distintas, por ejemplo aseo
y carnes. Si dos promociones compiten por una línea y cualquiera no es
combinable, gana la de mayor prioridad; los empates se resuelven por fecha de
creación e identificador.

La combinación promoción-canal es una política del tenant:

- desactivada: si una promoción aplica a la línea, se calcula sobre el precio
  público y reemplaza el canal; si no aplica, se usa canal y luego público;
- activada: si ambos existen, la promoción se calcula sobre el precio de canal;
  si falta uno, se usa el otro y finalmente el precio público.

No se crean campos de combinación con canal dentro de cada promoción.

La promoción pertenece al tenant (empresa), no a una sola sede. Su alcance se
declara para todas las sedes con `AppliesToAllBusinesses` o para una selección
con `PromotionBusinessScopes`. La definición, sus condiciones y sus beneficios
no almacenan `BusinessId`. Las claves compuestas por `TenantId` impiden asociar
una promoción con una sede de otra empresa.

Las reglas dirigidas a categorías guardan `ProductCategoryId` o
`ServiceCategoryId` como única identidad. No copian `CategoryName`: la interfaz
consulta el nombre vigente en el catálogo propietario. El resolvedor compara
exclusivamente el identificador y la administración valida que la categoría
esté activa y pertenezca al tenant desde el que se configura la promoción.

---

## 8. POS y sincronización

La primera sincronización incluye:

- precio base efectivo;
- canales activos del tenant de esa caja;
- asignaciones relevantes;
- tramos por cantidad configurados explícitamente;
- exclusiones configuradas;
- revisión;
- configuración de combinación del tenant;
- promociones activas con condiciones y beneficios cuyo alcance incluye la
  sede de la caja, sin duplicar productos.

Los cambios posteriores generan deltas:

- canal creado o modificado;
- tramo de precio o exclusión de canal creado, modificado o eliminado;
- asignación cambiada;
- producto excluido;
- precio base cambiado;
- costo o margen de producto cambiado cuando afecta el cálculo local;
- canal desactivado;
- promoción creada, modificada, desactivada o con alcance de sedes cambiado;
- política del tenant para combinar promoción y canal modificada.

El enrolamiento no incrusta una copia potencialmente obsoleta de pricing en el
paquete de credenciales. Al reiniciar después de canjear el enrolamiento, POS
Edge dispara inmediatamente la sincronización completa sin esperar al canal de
eventos. Después, las invalidaciones anteriores hacen que la caja vuelva a bajar
el snapshot unificado de pricing y reemplace atómicamente definiciones de canal,
tramos configurados, exclusiones, asignaciones, promociones y política de
combinación en SQLite. El tamaño de esa sección depende de la configuración, no
del producto cartesiano entre canales y catálogo.

En una venta abierta se recalculan las líneas automáticas al agregar, quitar o
cambiar cantidad y al cambiar cliente. Así una regla como “compra tres” entra o
sale en el momento visible para el cajero. Las líneas con precio manual
autorizado permanecen congeladas. La confirmación no recalcula: persiste la
fotografía ya mostrada.

La fotografía conserva por separado el descuento promocional y el descuento
manual. `DiscountAmount` mantiene el descuento total requerido por los cálculos
fiscales y contables, mientras `PromotionDiscountAmount` identifica su porción
promocional en el borrador, el payload offline y `SalesDocumentLines`. Una
promoción automática no exige el permiso de descuento manual.

---

## 9. Pedidos

Cada pedido conserva el canal y precio usados.

Al recuperar o facturar:

- se conserva el precio del pedido;
- el servidor valida que el canal existía y era aplicable;
- no se recotiza silenciosamente;
- si el pedido solicita recotización, se muestra el cambio;
- la factura conserva referencia al canal del pedido.

En facturación múltiple, cada pedido utiliza su propio snapshot de canal. No se aplica un canal global al lote.

---

## 10. Interfaz web

### Administración

```text
Pricing
  Canales
  Asignaciones
  Exclusiones
  Historial
  Simulador
```

El simulador recibe:

- producto;
- cliente;
- sucursal;
- caja;
- fecha;
- cantidad.

Y explica:

```text
Precio base
Canal resuelto
Motivo de asignación
Exclusiones
Fórmula
Promociones
Precio final
```

### POS

Facturación muestra el canal activo cerca del cliente. El cambio manual requiere permiso y vuelve a validar precios.

### Lista de precios del canal

Cada fila del listado de canales y su acción `Ver` ofrecen el reporte **Lista de
precios del canal**. La consulta usa el resolvedor canónico de Pricing y muestra
producto, código, cantidad evaluada, precio público, precio efectivo del canal y
origen del cálculo. Solo incluye productos activos con precio vigente para el negocio
y elimina las exclusiones por producto, marca o jerarquía de categoría. En estrategias
escalonadas genera una fila para la cantidad uno y para cada mínimo de tramo, sin crear
una fórmula paralela en la UI.

---

## 11. Proyecto de base de datos

Las tablas se agregan en:

```text
Auraly.Database.sqlproj
```

Se mantiene:

- una base;
- `dbo`;
- un DACPAC;
- sin migraciones EF.

Todos los importes y porcentajes usan `DECIMAL`.

---

## 12. Criterios de aceptación

- Canales de precios están incluidos en el MVP.
- Las listas de precios heredadas continúan excluidas.
- Pricing y Promotions son módulos distintos.
- El canal puede asignarse por cliente, caja, sucursal o negocio.
- Existen exclusiones por categoría, marca o producto.
- Área, línea, grupo y subgrupo son profundidades de la categoría canónica y excluyen sus descendientes.
- Una exclusión se resuelve una sola vez en Pricing y produce precio público tanto en venta como en pedido y POS offline.
- La resolución tiene precedencia determinista.
- Impuestos no se modifican desde el canal.
- El precio aplicado conserva snapshots y explicación.
- Canales basados en costo no exponen el costo a la caja.
- Las cajas offline reciben configuración de canal y la resuelven localmente
  con el mismo motor usado por el servidor.
- Un cambio genera deltas solo para cajas afectadas.
- Cambiar cliente o composición del borrador recalcula únicamente líneas automáticas antes de confirmar.
- Pedidos conservan su canal.
- En la edición de escalas, una consulta de costo tardía conserva la cantidad
  y los valores ya digitados. Una respuesta de cálculo sólo actualiza el mismo
  producto y la entrada de precio o margen que originó esa consulta; nunca
  reemplaza una edición posterior ni agrega otra lectura para reconstruirla.
  Mientras llega el costo autorizado de un producto nuevo, se puede digitar la
  cantidad; precio y guardado esperan ese costo para validar el margen y el piso.
- La lista del canal agrupa las escalas por producto. «Editar» abre todas sus
  escalas y admite agregar, cambiar o retirar cantidades. Cada fila también se
  puede retirar individualmente. Al guardar el canal se registran en una sola
  transacción las nuevas versiones, los retiros y la selección de sincronización.
  El detalle usa los precios confirmados por esa respuesta.
- Las tablas pertenecen a `Auraly.Database.sqlproj`.

## Selección en Venta directa y Tienda

El permiso `sales.price_channels.select` habilita la selección explícita en la
cabecera del borrador. El catálogo paginado solo ofrece canales activos de la
sede. La creación de una empresa lo incluye para Administrador y Administrativo.
El despliegue registra el permiso sin alterar asignaciones existentes. En empresas
ya creadas se concede desde Roles. El cajero no lo recibe por defecto. La autorización se comprueba al listar y
al cambiar el canal, también en la caja instalada.

Al elegir, sustituir o quitar un canal se recalculan todas las partidas con
el resolvedor habitual, descartando precios y descuentos manuales anteriores.
Se conservan las reglas de costo mínimo y promociones. Sin selección explícita
se resuelve el canal aplicable del cliente y, en su ausencia, el precio normal.
Recuperar un pedido conserva los importes capturados. Cambiar solo una cantidad
recalcula el total de esa partida con el precio unitario vigente en el borrador.
Una selección explícita de canal sigue recalculando las partidas. La selección
pertenece al borrador y la ficha del cliente conserva su configuración.

Publicar primero el esquema y los servicios compatibles. La caja anterior no
ofrece estos controles. En una reversión se deben terminar antes los borradores
con canal explícito y conservar las columnas de la actualización.
