# SQL para revision del responsable

No se ha confirmado que estos scripts se hayan ejecutado en ninguna sede. Comparar el estado de cada base antes de aplicar cambios y respaldar los objetos y datos afectados.

- `20261203_editar_productos_obs_indicador.sql`: crea el indicador desactivado por compania si falta; revisar validaciones y activar solo cuando corresponda.
- `20261203_consulta_nota_credito_pdf.sql`: consulta de referencia de solo lectura, requiere completar los parametros; no instala objetos.
- `20261204_nota_credito_detalle_web.sql`: crea o actualiza el procedimiento de detalle. La API conserva una consulta alternativa cuando no existe; respaldar su definicion antes de actualizar. Si falla ALTER despues de crear el procedimiento provisional, corregir antes de usarlo.

Sintaxis analizada para SQL Server 2008; no se ejecutaron en bases ni se verifico comportamiento. Los SQL de otras carpetas son historicos y se aplican solo si el responsable determina que faltan. La reversion nunca se ejecuta por rutina.
