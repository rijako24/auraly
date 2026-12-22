# Ejecutar devoluciones de compra

## Requisitos

- .NET SDK y Node según la solución.
- SQL Server disponible en `AURALY_TEST_SQLSERVER` o `localhost\LOCAL`.
- DACPAC Release generado.

## Comandos

```powershell
dotnet build Auraly.Commerce.sln --configuration Release
dotnet test tests\Auraly.Foundation.Tests\Auraly.Foundation.Tests.csproj --configuration Release
dotnet test tests\Auraly.ServerSlice.IntegrationTests\Auraly.ServerSlice.IntegrationTests.csproj --configuration Release
dotnet test tests\Auraly.Pos.Edge.Host.Tests\Auraly.Pos.Edge.Host.Tests.csproj --configuration Release
cd admin
npx tsc --noEmit
npm run build
npm run test:pos
```

La suite de integración crea una base aislada, despliega `database/Auraly.Database/bin/Release/Auraly.Database.dacpac`, ejecuta los escenarios y elimina únicamente esa base temporal.

## Uso web

1. Iniciar API y Admin en desarrollo con SQL de pruebas y RabbitMQ.
2. Ingresar con permisos de devoluciones.
3. Abrir `Operaciones > Devoluciones a proveedores`.
4. Buscar una entrada procesada.
5. Seleccionar cantidades o usar `Devolver todo lo disponible`.
6. Elegir motivo y confirmar.
7. En **Devoluciones realizadas**, buscar por nota, entrada o factura, o filtrar por proveedor y fecha. Cada fila permite ver el detalle y reimprimir la copia operativa. Las notas por valor también aparecen en esta pestaña.

El documento resultante tiene formato `DCP{serie}-{consecutivo de 8 dígitos}`.

## Medir la corrección desde el navegador

Usa `ASPNETCORE_ENVIRONMENT=Development`, `Auraly__Processing__Transport=RabbitMq`
y un vhost local de pruebas. Configura la conexión y los nombres de las colas
documental, contable, fiscal y de reporting del host. Para devoluciones internas
de prueba se puede deshabilitar el consumidor fiscal. Comprueba que los
consumidores documental y contable estén activos.

El transporte de `Testing` ejecuta los consumidores en línea para las pruebas
deterministas. Su tiempo HTTP incluye la contabilización y el reporting. Con
RabbitMQ, mide desde **Guardar corrección** hasta el HTTP 202, y mide por
separado el procesamiento con `DocumentProcessingJobs.StartedAt` y
`CompletedAt`, y el asiento con `AccountingPostingJobs.CompletedAt`.

Ejecuta `e2e/goods-receipt-browser-regression.spec.ts` con el filtro
`retoma el cargo existente` y el perfil local aislado. La prueba mide la
aceptación en el navegador y reenvía la corrección contabilizada con su clave
original. Comprueba que conserve el documento, el asiento, las cantidades y
el saldo resultante, incluida la deuda del comprobante vinculado a la compra.
