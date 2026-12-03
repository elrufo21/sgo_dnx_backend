# Pagos de venta en Caja Chica

## Alcance

Los pagos de venta se registran en `CajaDetalle` de la caja activa del usuario y se consultan desde Movimiento de Caja Chica.

## Reglas de registro

- La captura HTML envía el usuario que emite la venta como `UsuarioId`; el procedimiento usa ese dato para obtener su caja activa.
- Antes de registrar una venta, `uspinsertarNotaBweb` exige una asistencia de hoy vinculada al `PersonalId` del usuario cuando el indicador `ASISTENCIA` de su compañía está activado. Si no existe, devuelve `NO ASISTIO` y no escribe la nota. El flag está en **Configuración > Caja** y no altera procedimientos de escritorio.
- Las escrituras del módulo web Caja Chica también requieren asistencia del usuario autenticado; ver [validación de asistencia en Caja](validacion-asistencia-modulos-caja.md).
- En IOC/Cashbill (`ConceptoOBS = VENTA`), un depósito, tarjeta, Yape o la parte digital de un pago mixto crea una `SALIDA`, igual que el escritorio.
- En Venta Libre (`ConceptoOBS = VENTA LIBRE`) se crea un `INGRESO` por el total; si tiene una parte digital, se crea además su `SALIDA` por el depósito.
- La salida se guarda con `NotaId = 0`, `NotaIdB = NotaId`, estado `D` y el detalle completo de la venta OBS.
- El listado de Movimiento de Caja Chica replica `usplistarDetaCaja`: solo considera movimientos con `NotaId = 0` y `Vista` vacía. Las transacciones asociadas a una nota no se muestran ni se totalizan allí.
- Los movimientos automáticos con estado `D` no se pueden eliminar desde Caja Chica; el escritorio también los bloquea. La tabla mantiene el tachito desactivado y gris, y el backend rechaza la eliminación incluso si se intenta invocar el endpoint directamente.
- Mientras una instancia anterior del backend aún no devuelve el estado, la interfaz reconoce por el detalle las ventas automáticas para mantenerlas bloqueadas.
- El efectivo no crea una fila automática en `CajaDetalle`, como en el escritorio.
- Una venta OBS (`ConceptoOBS = VENTA`) no se suma como ingreso en el listado ni en el cierre de caja. Su importe se obtiene desde OBS para formar `TOTAL EFECTIVO`, descontando todas las salidas, igual que el escritorio. `VENTA LIBRE` y los ingresos manuales sí permanecen como ingresos de caja.
- En el listado, un pago en efectivo se muestra solo como `EFECTIVO`; el valor técnico `-` de entidad no se presenta.
- Los pagos de documentos pendientes se conservan en `uspInsertarPagoVarios`, que ya usa la lógica del escritorio.
- El listado de pendientes y su contador consultan únicamente `usplistarPagoVariosWEB` con el ID del usuario. Si el procedimiento no devuelve documentos, ambos muestran cero; no se buscan pendientes por nombre ni en otras cajas mediante una consulta alternativa. El procedimiento instalado determina la caja y las condiciones del listado.
- En **Pago Varios**, `YAPE`, `YAPE/EFECTIVO` y `TARJETA` asignan automáticamente la entidad `BCP`. La API fuerza `BCP` para esos medios aunque la solicitud enviada incluya otra entidad.
- Una venta con condición `PAGO/VARIOS` se crea pendiente con depósito cero y no exige número de operación. La operación se registra posteriormente en `uspInsertarPagoVarios` cuando se realiza el pago.
- Al consultar una venta registrada sin forma de pago, el formulario muestra `-` y conserva los importes de pago registrados. Al crear una venta, el selector mantiene sus validaciones habituales.
- El historial de pagos realizados se consulta directamente desde `PagoVarios` por rango de fechas, como el panel histórico del escritorio. En el modal, el buscador amplio a la izquierda filtra inmediatamente los pagos cargados por fecha, descripción, forma de pago, entidad, operación, usuario o importes; la paginación refleja las coincidencias. Los filtros de fecha y el botón de consulta están a la derecha y se acomodan en otra línea cuando falta espacio. Para buscar en otro periodo, primero consultar sus fechas.
- Eliminar un pago realizado requiere la clave de un administrador y ejecuta `uspEliminarPagoV`, igual que el escritorio: elimina el pago, sus detalles y movimientos de caja, y devuelve los documentos a pendiente.

## Procedimientos involucrados

- `dbo.uspinsertarNotaBweb`: ventas nuevas al contado.
- `dbo.uspInsertarPagoVarios`: pago de documentos pendientes (validado, sin modificación).

## Aplicación

Si una venta al contado devuelve `OPERACION_REQUERIDA` aunque la solicitud sí envíe `NroOperacion`, verificar que `uspinsertarNotaBweb` lea los campos 30-44 del encabezado. El script `20261014_reparar_parser_uspinsertarNotaBweb.sql` completa esas asignaciones sin reemplazar el resto del procedimiento instalado; ejecutar en la misma base configurada para la API. La API solo debe continuar a SUNAT si el procedimiento devolvió un `NotaId`; ante un rechazo, devuelve el resultado SQL directamente y no intenta emitir el comprobante.

En bases que ya tienen el procedimiento completo, aplicar `20260826_uspinsertarNotaBweb_pago_varios_sin_operacion.sql`. Para una instalación desde cero, aplicar `20260824_uspinsertarNotaBweb_completo_ubigeo_y_fecha_edita.sql` y después `20260824_uspInsertarPagoVarios_movimientos_caja_chica.sql`.

Para incorporar la validación configurable en una base existente, aplicar `20261014_configurar_validacion_asistencia_indicador.sql`. El script crea el indicador activado para cada compañía que no lo tenga y actualiza `uspinsertarNotaBweb`, tanto si la validación anterior ya estaba instalada como si aún no existía.

Para el cálculo del consolidado OBS en flujo de caja, revisar `caja-flujo-obs.md` y aplicar `20260826_caja_obs_consolidado.sql`.

Para corregir filas repetidas en Pendientes de Pago Varios, aplicar `20260929_fix_usplistarPagoVariosWEB_duplicados.sql`. El cambio afecta el listado; no elimina ni anula comprobantes.
