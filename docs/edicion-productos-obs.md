# Sustitución de productos antes de emitir

El indicador raíz `VENTAS/EDITAR_PRODUCTOS_OBS` se interpreta por compañía: ausente o 0 conserva el bloqueo y 1 permite editar los productos de una captura nueva cuando la extensión proporciona el total OBS. El script [20261203_editar_productos_obs_indicador.sql](../scripts/sql/20261203_editar_productos_obs_indicador.sql) prepara el indicador desactivado; la persona administradora SQL debe revisar y ejecutarlo, y puede activar la compañía deseada con la instrucción comentada. No se ha ejecutado automáticamente.

En **Configuración → Ventas y boletas → Productos capturados del OBS**, el usuario autorizado puede habilitar o deshabilitar el reemplazo para su compañía. `PATCH /api/v1/Compania/{id}/editar-productos-obs` requiere `CONFIGURACION.VENTAS_BOLETAS`, comprueba que la compañía corresponda a la sesión y guarda el indicador mediante el mecanismo existente. El cambio no requiere modificar objetos SQL ni reemplaza la validación del total al confirmar.

La extensión lee el `TOTAL` de `#section-9`; el formulario conserva ese valor en su borrador y exige que el total final coincida al centavo. Al confirmar, `POST /Nota/crearOrden` vuelve a verificar el indicador de la compañía autenticada, la transacción, el importe enviado y el total calculado de las líneas menos descuento antes de registrar o emitir. La API recibe el total OBS desde la extensión a través del navegador; no dispone de una verificación independiente contra OBS. Las rutas y clientes anteriores que no envían `totalObsOriginal` conservan su comportamiento anterior.

El cambio se limita a antes de emitir; no modifica comprobantes existentes. El procedimiento de registro existente recibe las líneas definitivas para sus movimientos de inventario. Debe validarse en beta con una captura real y los permisos correspondientes, sin probar escrituras en SQL sin autorización expresa. El HTML de muestra corresponde a una factura; boletas e IOC requieren verificar su estructura antes de habilitarlo en ellas.

Cuando la edición no está disponible, la pantalla informa si el indicador está desactivado o no se pudo cargar, o si falta el total de OBS y es necesario actualizar la extensión y capturar otra vez.

Al recibir una captura, la pantalla vuelve a consultar la configuración de la compañía. Si el indicador se activa mientras la venta ya está abierta, el aviso ofrece **Actualizar configuración** sin tener que descartar la captura.
