# SQL de la sesión del 30/11/2026

Los tres scripts están preparados; no fueron instalados por esta entrega. El responsable SQL debe revisar la base de esta sede y aplicar solo los que necesite antes de publicar la API y el frontend:

1. 20261130_uspListarArchivosWEB.sql: listado de ingresos y salidas generales.
2. 20261130_uspConceptosOBSWEB.sql: reporte de ventas que no se capturaron.
3. 20261130_revertir_caja_factura_web.sql: anulación individual de factura; reproduce la regla de escritorio para movimientos del día.

Los procedimientos originales de escritorio no se modifican. La regla de anulación puede modificar una caja cerrada del mismo día y elimina detalles por NotaIdB, referencia que también puede corresponder a otro origen: verificar los datos antes de instalar. Las facturas de días anteriores no modifican caja. No se corrigen registros antiguos automáticamente.

Sintaxis verificada con TSql100 (SQL Server 2008), sin ejecutar escrituras. Los otros SQL del paquete son históricos de referencia: no ejecutarlos por rutina. Revisar versiones y dependencias específicas de la sede. Respaldar la base conforme al procedimiento del administrador.