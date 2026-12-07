# Almacenamiento local de imágenes

Las imágenes adjuntas en **Caja Chica** y **Depósitos principales de centros** se guardan en la computadora servidor, en `D:\SGO\media`. La API las publica en la ruta `/media`; la base de datos conserva solo la ruta virtual, por ejemplo `/media/caja-chica/2026/09/<archivo>.webp` o `/media/depositos-centro/2026/09/<archivo>.webp`.

En desarrollo se guardan automáticamente en `src\Api\App_Data\media`, por lo que no se requiere la unidad `D:` local.

## Configuración en IIS

La sección `LocalMedia` del `api/appsettings.json` define el disco y la ruta pública. El Application Pool del sitio **SGO API** debe tener permiso **Modificar** sobre `D:\SGO\media`. La carpeta se crea al iniciar la API.

El sitio web resuelve las rutas `/media/...` de Caja Chica contra la URL de la API. Las URL completas existentes de Cloudinary permanecen compatibles. Los archivos CPE, Productos y Personal continúan en su almacenamiento actual.

## Operación

- Se permiten JPG, PNG y WEBP de hasta 5 MB.
- La API separa los comprobantes por carpeta de módulo: `caja-chica` y `depositos-centro`.
- Cada archivo recibe un UUID; no se usa el nombre enviado por el usuario.
- Incluir `D:\SGO\media` en la copia de seguridad del servidor junto con la base de datos.

## Movimiento de Caja Chica

Para confirmar el comprobante seleccionado en un movimiento existente, utiliza el botón **Guardar**.

`POST /api/v1/PettyCashMovement/{id}/image` adjunta o reemplaza una imagen de un movimiento de la caja activa; recibe `usuarioId`, `rutaImagenActual` e `imagen` en `multipart/form-data` y valida JPG/PNG/WEBP hasta 5 MB. Para quitarla, recibe `eliminarImagen=true` en lugar del archivo y deja vacía `CajaDetalle.RutaImagen`. Comprueba que la ruta actual no haya cambiado antes de guardar. La imagen anterior se conserva en el almacenamiento; los demás datos del movimiento no se modifican. Usa la columna existente y no requiere instalar objetos SQL.
