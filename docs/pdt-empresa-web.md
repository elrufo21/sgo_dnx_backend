# PDT Empresa web

## Propósito

El módulo PDT Empresa consulta procedimientos exclusivos de la web, sin modificar los procedimientos usados por el escritorio.

La columna **Estado** usa `DocumentoVenta.DocuEstado`, excepto cuando la nota vinculada tiene `NotaPedido.NotaEstado = 'ANULADO'`; en ese caso muestra `ANULADO`. El reporte incluye documentos anulados dentro del rango. Las notas de crédito se muestran como filas separadas y con importes negativos. El procedimiento convierte a texto vacío o cero los datos nulos opcionales para evitar que la concatenación SQL omita la fila completa.

## Consulta de notas de crédito

`GET /api/v1/NotasCredito?fechaInicio=YYYY-MM-DD&fechaFin=YYYY-MM-DD` lista por fecha de emisión los documentos `TipoCodigo = '07'` de la compañía del usuario autenticado. `GET /api/v1/NotasCredito/{id}` devuelve la cabecera y las filas de `DetalleDocumento` de esa nota, cuando existen. Ambos requieren `CONTABILIDAD.VER`, son de solo lectura y no crean ni modifican objetos SQL. La descripción del detalle procede del producto vinculado; si no existe, se muestra vacía. La referencia procede de `DocuNroGuia`.

Para el PDF, `DocuGravada` y `DocuDescuento` se consultan cuando existen en `DocumentoVenta`; si faltan, se devuelven como `null`, sin impedir la visualización de la nota.

La API usa `dbo.uspNotaCreditoDetalleWeb` cuando está instalado y, si aún no existe, mantiene la consulta anterior. Instalar [20261204_nota_credito_detalle_web.sql](../scripts/sql/20261204_nota_credito_detalle_web.sql) en cada base utilizada por la API. El procedimiento determina el documento original una sola vez y devuelve los mismos dos conjuntos de resultados (cabecera y detalles). No crea índices; conviene revisar el plan de ejecución y medir los tiempos en cada base antes de proponerlos.

El script usa sintaxis compatible con SQL Server 2008: crea un procedimiento provisional si no existe y después lo altera. El responsable SQL debe respaldar cualquier definición existente y revisar el resultado; si falla el lote ALTER después de crear el provisional, debe corregirlo antes de utilizar la función.

## Procedimientos

- `dbo.LDdocumentosweb`: recibe `@FechaInicio` y `@FechaFin`, y devuelve las ventas en el formato delimitado que usa PDT Empresa.
- `dbo.uspListarComprasweb`: lista compras paginadas. Incluye `CompraPercepcion` como `NULL` porque la columna no existe en la base D2108 actual, manteniendo el contrato de la API.

Para que los anulados aparezcan y el estado de la nota vinculada prevalezca en el PDT, ejecutar [20261007_pdt_empresa_estado_anulado.sql](../scripts/sql/20261007_pdt_empresa_estado_anulado.sql). Si se ejecutó una versión anterior de ese archivo, volver a ejecutar la versión actualizada.

## Aplicación

Ejecutar los scripts de `scripts/sql` con fecha `20260825` antes de publicar o reiniciar la API. Los procedimientos originales no se modifican.
