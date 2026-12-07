# Contexto persistente: deploy-dxncomas

Leer este archivo antes de continuar cualquier trabajo de despliegue para DXNCOMAS. Describe el estado confirmado y las restricciones acordadas con el usuario; actualizarlo cuando cambien.

## Dos casos de despliegue: mantener separados

| Caso | Base de datos | Servidor / IP | Frontend | API |
|---|---|---|---|---|
| DXN_ICA | `DXN_ICA` | `192.168.1.38` | `http://192.168.1.38:8080/login` | `http://192.168.1.38:8081/api/v1` |
| DXNCOMAS | `DXNCOMAS` | `SERVER-NEW`, `192.168.18.47` | `http://192.168.18.47:8080` | `http://192.168.18.47:8081/api/v1` |

Estas son instalaciones distintas. No reutilizar entre ellas el ZIP, IP, CORS, `appsettings.json`, conexion de base de datos ni credenciales del otro caso. Los paquetes completos verificados más recientes para ICA y COMAS son los builds del **2026-11-06**, documentados al final. Se prepararon y verificaron localmente, sin subirlos a los servidores ni ejecutar SQL.

## Servidor y alcance de DXNCOMAS

- Servidor destino: `SERVER-NEW`, Windows Server 2022 Standard, x64.
- Servirá el sistema a las PCs de la LAN; no se planeó exposición a Internet.
- IP manual: `192.168.18.47/24`; gateway `192.168.18.1`.
- Rutas del despliegue: web `C:\SGO\web`, API `C:\SGO\api`, medios `C:\SGO\media`.
- IIS está instalado y `W3SVC` está activo. También se instaló IIS URL Rewrite.
- Sitio `SGO Web`: binding `http 192.168.18.47:8080`, ruta `C:\SGO\web`.
- Sitio `SGO API`: binding `http 192.168.18.47:8081`, ruta `C:\SGO\api`.
- Los sitios y grupos de aplicaciones se crearon. Para probar la web usar `http://192.168.18.47:8080`; `localhost:8080` devuelve `400 Invalid Hostname` porque el binding es específico a la IP.
- El Hosting Bundle ASP.NET Core `7.0.20` x64 ya se instaló. Se confirmó el runtime en `C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App\7.0.20` y `W3SVC` quedó iniciado.

## Versiones: conservar sin cambios

- El backend original usa `net7.0` y `global.json` fija SDK `7.0.410`.
- No actualizar framework, SDK ni paquetes como parte de este despliegue sin que el usuario lo solicite expresamente. Un intento previo cambió a .NET 10 sin autorización; los `.csproj` y `global.json` fueron restaurados a .NET 7.
- No usar los paquetes `deploy-192.168.18.47-20261019-235644.zip` ni `deploy-192.168.18.47-20261019-235819.zip`: se generaron con `net10.0`.
- Paquete histórico generado con `net7.0`: `artifacts/deploy-192.168.18.47-20261020-000405.zip`. Fue copiado y extraído bajo `C:\SGO`; para una actualización completa usar el paquete limpio más reciente documentado abajo.
- Ese ZIP se creó antes de corregir el `LocalMedia:RootPath`; su `api/appsettings.json` podría volver a poner `D:\SGO\media` si se extrae otra vez. No volver a extraerlo encima del despliegue actual. El generador y la plantilla locales ya se corrigieron; regenerar un paquete antes de un redeploy completo.
- .NET 7 ya no tiene soporte de Microsoft. Registrar este riesgo y mantenerlo visible, pero no actualizar la versión sin autorización; cualquier migración futura debe ser un trabajo separado y probado.

## Estaciones cliente de DXNCOMAS: extensión y agente

- Después de desplegar la actualización completa, usar `extension/` y `print-agent/` del paquete COMAS más reciente indicado abajo. El paquete anterior sigue en `C:\SGO` hasta que se actualice; no mezclar sus archivos con los del build nuevo. No usar las carpetas del paquete DXN_ICA: son destinos distintos.
- Instalar la extensión de producción en cada navegador Brave/Chrome que use DXN: abrir `brave://extensions` o `chrome://extensions`, activar modo desarrollador, elegir **Cargar descomprimida** y seleccionar la carpeta `extension` con `manifest.json`. El manifest incluye el origen de COMAS `http://192.168.18.47:8080`.
- Instalar `print-agent/` en cada PC que tenga impresora. Requiere Node.js 20 o superior; ejecutar `npm.cmd ci` dentro de la carpeta y luego `powershell -ExecutionPolicy Bypass -File .\install-service.ps1` desde PowerShell como administrador. `npm.cmd` evita el bloqueo de `npm.ps1` por la política de scripts de PowerShell. La configuración ya preparada contiene el origen COMAS y el token que debe corresponder al frontend; conservarla sin publicar el token.
- Comprobar en cada PC con `Invoke-WebRequest http://127.0.0.1:5174/health`. El agente es local a cada estación y debe estar activo en la PC desde la cual se imprime. Si el servicio no ve una impresora instalada solo para el usuario, configurar el servicio para iniciar con una cuenta que tenga acceso a esa impresora.
- De este ZIP tomar únicamente las carpetas del agente y la extensión para las estaciones. Su configuración de API no es un paquete de actualización seguro para volver a extraer completo sobre el servidor.
## SQL: no tocar

- El usuario indicó expresamente que otra persona se encarga de SQL y que por ahora no se toque.
- SQL Server instalado: instancia predeterminada `MSSQLSERVER`, SQL Server 2008 R2 Standard (versión observada `10.50.1600.1`). La base `DXNCOMAS` estaba `ONLINE`, compatibilidad `100`.
- No restaurar bases, cambiar configuración/servicios/compatibilidad, ejecutar scripts, migraciones, ni hacer pruebas de escritura. Para configurar la aplicación, pedir al responsable SQL los datos y permisos autorizados; eso no autoriza modificar la base.
- Excepción puntual autorizada el 2026-10-20: en la instancia local `DESKTOP-B6B71UA\SQLEXPRESS01`, base `DXNCOMASWEB`, se procesaron los cuatro scripts incrementales entregados: se actualizaron los procedimientos `dbo.usp_Maquina` y `dbo.uspListaDocumentosWEB`; el parche de impresoras no encontró índice/restricción que quitar; la normalización de indicadores abortó en su prevalidación por duplicados. No se ejecutaron en `SERVER-NEW` ni en `DXNCOMAS`.
- Antes de los cambios se guardaron las definiciones anteriores en `artifacts/entregas/rollback_DXNCOMASWEB_20261020/`. La verificación posterior confirmó que `usp_Maquina` admite series repetidas y mantiene único el nombre de máquina; `uspListaDocumentosWEB` excluye las boletas del día actual y conserva la columna ICBPER.
- Se intentó `20261020_normalizar_indicadores_configuracion.sql`, pero la validación previa abortó antes de modificar filas al detectar 11 descripciones duplicadas para `CompaniaId = 1`. Revisar y resolver esos duplicados antes de volver a normalizar. También se ejecutó `20261020_maquinas_permitir_impresora_repetida.sql`; no encontró una restricción ni índice único sobre `Tiketera`, por lo que no hizo cambios.
- La captura de SSMS muestra SQL Authentication con el login `sa`; no recomendar `sa` para la aplicación. Solicitar una cuenta de aplicación con permisos necesarios.

## Build completo de actualización DXNCOMAS — 2026-10-20

- Paquete: `artifacts/deploy-DXNCOMAS-192.168.18.47-20261020-223558-final.zip`.
- Incluye frontend, API .NET 7 para Windows x64, extensión y agente, más los cuatro parches SQL incrementales del 2026-10-20.
- El frontend, la API, CORS, la extensión y `agent.config.json` se verificaron con el destino COMAS `192.168.18.47`; extensión y agente no conservan orígenes de DXN_ICA.
- El ZIP no incluye `api/appsettings.json`; mantiene separada `configuration/appsettings.template.json` para no sobrescribir la cadena de conexión ni secretos del servidor.
- Compilación Vite y publicación .NET 7 exitosas; se mantiene una advertencia de bundle grande en frontend y advertencias preexistentes del backend.
- Los SQL se incluyen solo para el DBA. Ninguno se ejecutó y no se hizo despliegue al servidor.
- El normalizador de indicadores conserva filas y valores (`ValorTexto1`, `ValorNum`, `ValorDecimal`); actualiza metadatos y aborta sin cambios si encuentra duplicados o relaciones inválidas. Verificar DXNCOMAS por separado antes de ejecutarlo.
- SHA-256: `0138EA34A61DB258FE890A58100F010940BB0DF697BCB702EE8057E6B361EA19`.
- El build incluye un token compartido para el agente. Tratar el ZIP como confidencial y mantener juntos el agente y el frontend del mismo build.
## Paquete de actualización DXN_ICA — 2026-10-20

- El servidor DXN_ICA indicado por el usuario es `192.168.1.38`: frontend `http://192.168.1.38:8080/login`, API `http://192.168.1.38:8081/api/v1`.
- El primer ZIP se generó por error con `192.168.18.47` (la IP de `SERVER-NEW`) y queda **supersedido; no usarlo para DXN_ICA**.
- Paquete corregido: `artifacts/deploy-DXN_ICA-192.168.1.38-20261020-210610-final.zip`.
- Compilación verificada: frontend Vite exitoso; API publicada como ASP.NET Core Windows x64 framework-dependent, .NET 7; el runtimeconfig confirma .NET 7. El frontend conserva una advertencia de tamaño del bundle y la API presenta advertencias preexistentes, sin errores de compilación.
- El ZIP incluye frontend, API, extensión, agente de impresión y los cuatro scripts SQL incrementales del 2026-10-20. No contiene `.git`, carpetas `tmp-build-*` ni `api/appsettings.json`.
- La plantilla segura está en `configuration/appsettings.template.json`. En el servidor se debe conservar su `api/appsettings.json` actual para no reemplazar conexión ni secretos. La plantilla contiene CORS para `http://192.168.1.38:8080`.
- Los scripts SQL se entregan para revisión del responsable de SQL y no se ejecutaron durante la preparación del paquete. El script de indicadores no elimina filas ni cambia `ValorTexto1`, `ValorNum` o `ValorDecimal`; cambia solo `Area`, `TipoIndicador` e `IdIndicador` tras validar datos y aborta si detecta duplicados o relaciones inválidas.
- El paquete solo fue generado localmente: no se copió ni desplegó en el servidor y no se hicieron escrituras en ninguna base de datos.
- SHA-256 del ZIP corregido: `A8C760A71BBA3FDCC318B0668981DA31AF9C6203E48258592E7CE21460E5055D`.
- El ZIP contiene un token compartido para extensión/agente de impresión; transferirlo solo a destinos autorizados.
## Configuración de SERVER-NEW (192.168.18.47 / DXNCOMAS)

- El `appsettings.json` desplegado tenía `ConnectionStrings:DefaultConnection` vacío; por tanto, el API no está conectado a `DXNCOMAS` y el inicio de sesión no puede completarse.
- También estaban vacíos correo y servicios externos; no asumir que esas funciones están configuradas.
- `JwtSettings:Key` vacío provoca un error explícito durante el arranque en `src/Api/Program.cs`. Se generó una clave localmente en el servidor y se reinició el grupo de aplicaciones `SGO API`. No mostrar ni copiar esa clave en documentación o chat.
- `LocalMedia:RootPath` se corrigió en el servidor a `C:\SGO\media`. También se corrigió la plantilla y `scripts/deploy/prepare-server-new.ps1` para que paquetes futuros usen esa ruta.
- La configuración del correo emisor ahora puede guardar su contraseña de aplicación protegida en `dbo.Indicador`. Antes de usar esa pantalla en producción, configurar `DataProtection__KeysPath=C:\SGO\keys`, crear la carpeta y dar permisos de lectura/escritura a la identidad del Application Pool `SGO API`; conservar y respaldar esa carpeta durante futuras publicaciones.
- CORS está configurado para `http://192.168.18.47:8080` y `http://localhost:8080`. Usar la URL con IP para pruebas desde otras PCs.
- El preflight CORS `500` visto previamente podía deberse a que el API no arrancaba por la clave JWT vacía. Después de generar la clave no se ha confirmado todavía el resultado del nuevo preflight.
- La ruta de acceso es `POST /api/v1/User/acceso`. Cuando el preflight funcione, el POST seguirá sin poder consultar usuarios hasta que el responsable SQL entregue una cadena de conexión autorizada.
- Patrón de cadena esperado, completar solo con datos del responsable SQL y guardar el secreto únicamente en el servidor:
  `Server=192.168.18.47;Database=DXNCOMAS;User Id=<usuario_app>;Password=<secreto>;Encrypt=True;TrustServerCertificate=True;MultipleActiveResultSets=True;`
- El proveedor actual es `Microsoft.Data.SqlClient` 5.0.1. SQL 2008 R2 es legado: si aparece un error TLS/cifrado, no desactivar cifrado ni modificar SQL a ciegas; coordinarlo con el responsable de la BD.

## Próximos pasos de SERVER-NEW

1. Confirmar desde el navegador que `OPTIONS` (preflight) a `/api/v1/User/acceso` ya responde `200` o `204` y permite el origen `http://192.168.18.47:8080`.
2. Solicitar al responsable SQL la cadena de conexión y la cuenta autorizada de aplicación. No pedir que se pegue la contraseña en el chat.
3. Guardar la conexión en `C:\SGO\api\appsettings.json`, reiniciar únicamente el grupo `SGO API` y probar el acceso.
4. Configurar credenciales de correo y servicios externos cuando sus responsables las proporcionen.

## Seguridad del paquete

El paquete contiene un token compartido para la extensión/agente de impresión. Tratar los ZIP como confidenciales y transferirlos solo al servidor y a estaciones autorizadas.







## Pendiente para la siguiente publicacion: optimizacion de listados

El codigo nuevo de Caja y Facturas de servicio requiere aplicar previamente los archivos 01, 02 y 03 de `scripts/sql/20261020_optimizacion_listados/` en la BD de cada destino. No se aplicaron en ninguna base ni estan incluidos en los ZIP historicos documentados arriba. La carpeta contiene indices, dos procedimientos nuevos y reversion separada; conserva los datos de Indicador y los SP anteriores. Ver [detalle y orden](../scripts/sql/20261020_optimizacion_listados/README.md).

El generador `prepare-server-new.ps1` copia esta carpeta SQL a los paquetes futuros y avisa del requisito. No ejecuta los scripts. API y frontend deben actualizarse juntos una vez aplicados los SP. Se mantiene .NET 7, las IP y la separacion entre ICA y COMAS.

## Builds vigentes de COMAS e ICA — 2026-10-21

- **DXNCOMAS**: `artifacts/deploy-DXNCOMAS-192.168.18.47-20261021-001052-final.zip`. Web `http://192.168.18.47:8080`, API `http://192.168.18.47:8081/api/v1`. SHA-256: `A379C27E5CEC8548C84F98005EF2B963826D79A83F13ADE1C4BFCF693B089F99`.
- **DXN_ICA**: `artifacts/deploy-DXN_ICA-192.168.1.38-20261021-001215-final.zip`. Web `http://192.168.1.38:8080`, API `http://192.168.1.38:8081/api/v1`. SHA-256: `FE5F0553492561A132F09E06B9845EF881D7ABBF85A0B4BE69DE9909FBCE71F3`.

- Ambos incluyen frontend compilado con Vite, API .NET 7 Windows x64 framework-dependent, extension, agente y la carpeta `sql/20261020_optimizacion_listados/` con instrucciones. Los DLL de la API son identicos en ambos paquetes; cada frontend fue compilado por separado con su URL destino.
- Antes de publicar la API nueva, el responsable SQL debe aplicar 01 indices, 02 procedimiento de Caja y 03 procedimiento de Facturas de servicio en la BD de cada destino, si aun no se aplicaron. `04_reversion.sql` no se ejecuta durante la actualizacion.
- No contienen `api/appsettings.json` ni configuraciones de desarrollo: conservar el appsettings actual de cada servidor. La plantilla segura y CORS del destino estan separados en `configuration/appsettings.template.json`. Conservar las carpetas media y keys.
- Verificados dentro de cada ZIP: URL compilada, ausencia de la IP del otro destino, CORS, extension, agente/token consistente, .NET 7, RID win-x64, web.config de IIS y coincidencia exacta de los SQL revisados. Verificacion repetible con `scripts/deploy/verify-package.ps1 -PackagePath <zip> -ServerName <ip>`.
- Se corrigio el generador para excluir .git, dependencias y logs del agente, separar la plantilla de appsettings y adaptar el README/CORS al destino. El proyecto API excluye `tmp-build-*` de la publicacion. Una salida preliminar descartada quedo marcada `NO_USAR.txt` y sus archivos renombrados a `NO-USAR-*.invalid`; no es una entrega valida.
- Reporte local sin secretos: `artifacts/builds-COMAS-ICA-20261021.json`. No se ejecuto SQL ni se desplego en ningun servidor durante esta preparacion. El token de impresion forma parte de los paquetes: mantenerlos en destinos autorizados.

## Paquetes de extensión Firefox — 2026-10-21

- COMAS: `artifacts/firefox-extensions-20261021/SGO-DXN-Capture-Firefox-comas-0.2.0.xpi` (origen `http://192.168.18.47:8080`). SHA-256 `AE8C661D2070C691A10DC30D3E069B57BA33D8BCEB60DB15BAE65EB8677F73DB`.
- ICA: `artifacts/firefox-extensions-20261021/SGO-DXN-Capture-Firefox-ica-0.2.0.xpi` (origen `http://192.168.1.38:8080`). SHA-256 `704CAB0D04D618ECCD169ED2B6DF4DD6A4568A7A3D045EA815923EEEA83C08E3`.
- Incluyen manifest V3 compatible con Firefox (`background.scripts`), Gecko ID y declaración de categorías de datos que la extensión transfiere a SGO. Los paquetes Chrome/Brave no se modificaron.
- Son paquetes sin firma para prueba temporal desde `about:debugging` y se eliminan al cerrar Firefox. La instalación permanente requiere firma Mozilla. No se publicaron ni instalaron en ningún navegador.
- Se verificó el contenido raíz del XPI, URL del destino correcto, ausencia de la IP del otro servidor y sintaxis JavaScript con `node --check`.

### Corrección Firefox COMAS 0.2.1 — 2026-10-21

- Usar `artifacts/firefox-comas-20261021/SGO-DXN-Capture-Firefox-comas-0.2.1.xpi`
  en lugar del paquete COMAS 0.2.0 de arriba. SHA-256
  `C16E895B0CF6C4F8A82DCAEFECDA1AC4FC5E64CB89C26D1FD04A5A651DBBED3B`.
- El 0.2.0 abría SGO pero Firefox ignoraba los patrones con `:8080`, por lo que
  no cargaba el script de entrega. El nuevo manifest usa `http://192.168.18.47/*`
  y restringe el puerto con `include_globs`; background comprueba el origen exacto
  `http://192.168.18.47:8080` después de consultar las pestañas. No reutiliza :8081,
  localhost ni ICA. Además, un READY tardío de Ventas no descarta un resumen OBS.
- Generador compartido: desde `sgo_dnx_extension_dev`, ejecutar
  `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-firefox.ps1 -Target comas`.
  Reutiliza el puente corregido y el extractor/botones de producción. Guía:
  `sgo_dnx_extension_dev/docs/firefox-comas.md`.
- Verificado en Firefox 158.0.1, perfil aislado y datos simulados: pestaña nueva,
  cambios Venta/Resumen y reutilización de cada formulario; también selección
  del origen COMAS y sintaxis JavaScript. No se probó una sesión OBS real ni se
  instaló en el perfil personal. No requiere cambiar web/API, SQL ni agente.
- Cargar temporalmente desde `about:debugging#/runtime/this-firefox`, retirar la
  versión anterior y recargar las pestañas OBS/SGO. Sigue siendo un XPI sin firma;
  la instalación permanente requiere firma Mozilla. ICA 0.2.0 no se ha regenerado.

## Diagnóstico de papel excesivo en estación COMAS — 2026-10-21

- Estación del usuario: perfil `C:\Users\HP 800 G5`. El servicio `DNXPrintAgent` apunta a `Documents\print-agent\dnx-print-agent-service.exe` y usa `LocalSystem`. Un intento de usar la cuenta del usuario falló al iniciar; se regresó a Sistema local. No insistir con credenciales sin revisar el error real.
- El PDF del primer request recibido contiene una página completa de react-pdf, `226 x 836.1 pt` (aprox. `79.7 x 295 mm`), sin la tira extensa en blanco vista en las fotos. El request selecciona `EPSON TM-T20II RECEIPT`; no confundir con la TM-T20IV configurada en el agente de desarrollo.
- El usuario confirma que desde el visor de PDF imprime bien en la estación afectada; desde el agente sale una tira extensa en blanco con el ticket. Esto acota el fallo a la ruta de impresión del agente/servicio y el driver, pero no descarta diferencias entre preferencias de usuario y valores globales.
- Se añadió `printScale` opcional en `dnx-print-agent/src/config.mjs` y se pasa a `pdf-to-printer` en `src/server.mjs`. Vacío conserva el comportamiento anterior. El paquete de prueba local está en `tmp/dnx-print-agent-scale-fit-test.zip`, sin configuración con secretos ni dependencias. Las cinco pruebas unitarias pasaron; no prueban el resultado físico.
- El usuario copió los dos archivos actualizados desde el paquete extraído del escritorio a la carpeta Documents del servicio. Confirmó servicio Running y `printScale=fit`. Después confirmó con fotos que el papel excesivo persiste: **fit no es una solución confirmada**.
- Revisión del código upstream de SumatraPDF `3.4.6rel/src/Print.cpp`: intenta asignar el tamaño de la primera página del PDF, obtiene el papel efectivo del contexto del driver y centra la página con fit/shrink; noscale cambia la colocación, pero no garantiza eliminar avances o longitud de página del driver. No afirmar que omitir paperSize implica que Sumatra nunca solicita el tamaño del PDF.
- Hipótesis principal pendiente de confirmar en la estación: tamaño largo de rollo aceptado por Epson/centrado y/o avance al inicio o fin del documento. Revisar los valores globales de la impresora (Propiedades > Opciones avanzadas > Valores predeterminados de impresión), tamaño de papel y Feed and Cut, comparados con la configuración que funciona desde el visor. El manual oficial Epson TM-T20II distingue configuración por usuario/global y ajustes de avance/corte.
- No se modificaron SQL, frontend ni API en esta investigación. No hacer más cambios de escala ni nuevos builds hasta recoger la configuración efectiva de la impresora o realizar una comparación controlada entre Sumatra en sesión y el servicio.
- Prueba posterior del usuario: reducir 3276 mm no corrigió COMAS y su PC local imprime bien aun usando ese formato. No atribuir el problema únicamente al largo de papel configurado.
- Se preparó la carpeta local `tmp/dnx-print-agent-scale-fit-test` con dependencias mediante `npm.cmd ci`, configuración local con `printScale=fit` y token verificado contra el frontend de desarrollo sin mostrarlo. El ZIP original sigue sin configuración con secretos ni dependencias.
- El usuario instaló esa copia como servicio en su PC de desarrollo; se comprobó `DNXPrintAgent Running`, `StartName=LocalSystem`, apuntando al ejecutable de la carpeta de prueba. El usuario confirmó que imprime bien también como servicio. Ser servicio/LocalSystem por sí solo no reproduce el fallo; falta comparar la misma ejecución en la estación de COMAS.
- En la PC local se verificó con `Win32_Printer`: cola `EPSON TM-T20IV Receipt`, controlador `EPSON TM-T(203dpi) Receipt6`, puerto `TMUSB001`. En COMAS el request usa `EPSON TM-T20II RECEIPT` y las capturas muestran un diálogo con Receipt5; esto sugiere diferencias de controlador, pero se debe obtener DriverName/versión de COMAS antes de concluir o cambiar drivers. El archivo UNIDRV.DLL local es un componente Windows, su versión no equivale a la versión de Epson APD.
- COMAS confirmó por `Win32_Printer`: cola `EPSON TM-T20II Receipt`, DriverName `EPSON TM-T20II Receipt5`, PortName `ESDPRT001`. Son controladores distintos respecto de la PC local; el puerto Epson por sí solo no demuestra una falla y esto no autoriza reemplazar APD5 por APD6.
- El manual Epson Advanced Printer Driver Ver.5, M00062200-2EN Rev.B, apartado Paper Saver Setting (pág.93), ubica el recorte superior/inferior en Paper/Quality > Paper Source. Esa pestaña no se ha recibido aún en las capturas de COMAS. Comprobar el valor en los valores predeterminados globales antes de hacer más cambios de papel, escala o controlador. El agente actual no pasa bin/paper source, por lo que no impone ese ajuste.
- El usuario confirmó luego que ICA también usa EPSON TM-T20II Receipt5 y ESDPRT001 y funciona. El nombre del driver/puerto no basta para explicar COMAS; no atribuir el fallo únicamente a Receipt5 ni recomendar reemplazo por Receipt6 con estos datos.

## Paquete autorizado de captura sin imprimir — 2026-10-21

- El usuario pidió suspender temporalmente la impresión del agente en COMAS para no gastar papel, guardar el PDF exacto recibido y añadir registros. No continuar haciendo ensayos físicos hasta revisar esos archivos.
- Paquete: artifacts/print-agent-diagnostico-comas-20261021-v1.zip. SHA-256: B5382E7DEA78B8B53E37801C3B2683D27B4D1C116D5BCB906E0E9E33FA10DCC2. Contiene cuatro módulos src, configurar-diagnostico.ps1 y README; no incluye tokens, configuración de estación ni dependencias. Actualiza un servicio ya instalado.
- El activador, ejecutado por el usuario como administrador en la PC cliente, descubre la ruta real del servicio DNXPrintAgent, respalda src y agent.config.json, conserva los valores existentes, actualiza el código, activa diagnosticMode true, reinicia y exige que /health confirme build 20261021-diagnostics-v1 y modo activo. Si falla después de parar el servicio, lo deja detenido. No cambia la cuenta del servicio.
- En modo diagnóstico, POST /v1/print guarda bytes originales en diagnostics junto al agente, con un JSON individual y jobs.jsonl. Registra ID, fecha, equipo, usuario Windows, origen, opciones, tamaño y SHA-256, sin token/base64/texto del documento. No consulta ni llama a la impresora, tampoco como respaldo si guardar falla.
- Responde HTTP 409 con captured true y printed false para que el frontend actual muestre el bloqueo con ruta del PDF y no anuncie éxito de impresión. La consulta /health sigue respondiendo 200. No requiere build del front/back ni SQL. Los PDF se guardan en disco local, no hay descarga automática del navegador ni publicación por HTTP.
- Once pruebas automatizadas exitosas: bytes/hash, no llamadas de impresión al capturar o fallar, limpieza normal con impresión simulada, autenticación, CORS, salud, recuperación de cola tras error y respuesta 409. La prueba HTTP usó otro proceso/puerto temporal; no se imprimió papel ni se modificó el servicio local de prueba ya instalado. El script de activación se validó por sintaxis, pendiente de ejecutar por el usuario en COMAS.
- Guía completa: dnx-print-agent/docs/diagnostico-sin-imprimir.md. Para volver a impresión normal se usa el mismo script con -Desactivar, solo después de revisar los archivos.

## Extensión Chrome/Brave independiente COMAS — 2026-10-22

- Paquete: `artifacts/chrome-comas-20261022/SGO-DXN-Capture-Chrome-COMAS-0.2.1.zip`.
- SHA-256: `5834C34117BDD4A0610491BC5A3B9360215FB2D3DBDCB612CD1CF6925432E1F5`.
- Se tomó la extensión del build completo COMAS `deploy-DXNCOMAS-192.168.18.47-20261021-001052`; el manifest limita OBS y SGO a los orígenes previstos y SGO COMAS `http://192.168.18.47:8080`. El nombre visible identifica COMAS y la versión es 0.2.1.
- Instalar: extraer el ZIP y en `chrome://extensions` o `brave://extensions`, activar Modo desarrollador, pulsar **Cargar descomprimida** y seleccionar la carpeta `extension` que contiene `manifest.json`. Recargar las pestañas OBS/SGO. Retirar otra variante si genera botones duplicados.
- El paquete solo fue generado localmente; no se instaló en estaciones ni se modificó frontend/API/SQL.
## Build completo DXN_ICA — 2026-10-22

- Paquete: `artifacts/deploy-192.168.1.38-20261022-120020-final.zip`.
- Frontend: `http://192.168.1.38:8080`; API: `http://192.168.1.38:8081/api/v1`.
- SHA-256: `02E251DC7D5506CDC9FB70506F48818C64670EF64C2FEDC9E591E9978411FB40`.
- Incluye frontend, API Windows x64 framework-dependent (.NET 7), extensión, agente de impresión y los scripts SQL informativos `20261020_optimizacion_listados`. El ZIP omite `api/appsettings.json` para conservar la conexión y secretos propios del servidor.
- El paquete pasó `verify-package.ps1`: URLs y CORS corresponden a ICA, .NET/RID son net7.0/win-x64, no incluye IP de COMAS y la configuración del servidor no se reemplaza. El frontend compiló con una advertencia de bundle grande; la publicación del backend terminó con advertencias de análisis preexistentes.
- Los scripts SQL no se ejecutaron. Antes de publicar la API, el responsable de SQL debe confirmar/aplicar 01, 02 y 03 en la base DXN_ICA si aún están pendientes; `04_reversion.sql` es solo para una reversión autorizada. No se desplegó nada al servidor.
## Build completo DXNCOMAS — 2026-10-22

- Paquete: `artifacts/deploy-192.168.18.47-20261022-121755-final.zip`.
- Frontend: `http://192.168.18.47:8080`; API: `http://192.168.18.47:8081/api/v1`.
- SHA-256: `AA6F5F7E0F7C9B5DB83EB1ACCF7FBBD72DAACA1ACB462B065EE59577A8B7346F`.
- Incluye frontend, API Windows x64 framework-dependent (.NET 7), extensión, agente de impresión y los scripts SQL informativos `20261020_optimizacion_listados`. El ZIP omite `api/appsettings.json` para conservar la conexión y secretos propios del servidor.
- El paquete pasó `verify-package.ps1`: URLs y CORS corresponden a COMAS, .NET/RID son net7.0/win-x64, no incluye IP de ICA y la configuración del servidor no se reemplaza. El frontend compiló con una advertencia de bundle grande; el backend terminó correctamente.
- Los scripts SQL no se ejecutaron. Antes de publicar la API, el responsable de SQL debe confirmar/aplicar 01, 02 y 03 en DXNCOMAS si aún están pendientes; `04_reversion.sql` es solo para una reversión autorizada. No se desplegó nada al servidor.
## Frontend solamente para ICA y COMAS — 2026-10-22

- ICA: `artifacts/front-DXN_ICA-192.168.1.38-20261022-145738-final.zip`; API compilada `http://192.168.1.38:8081/api/v1/`; SHA-256 `D242126EC9418855915EE28517792F4F6AFB80DCDD08819A05FE717A96B954E6`.
- COMAS: `artifacts/front-DXNCOMAS-192.168.18.47-20261022-145738-final.zip`; API compilada `http://192.168.18.47:8081/api/v1/`; SHA-256 `BE910FF6F13D384FD19B70C9D6DE40BF798CB937AA3CDB2D200198377AB54D21`.
- Ambos paquetes contienen solo el frontend compilado bajo `web/` y un README. No incluyen API ni SQL. Se verificó que cada bundle contiene su propia URL de API y no contiene la IP del otro destino.
- Para publicarlos, copiar el contenido de `web/` a la raíz del sitio web correspondiente. Los paquetes se generaron localmente; no se copiaron a los servidores.
## Frontend solamente para ICA y COMAS — 2026-10-23

- DXN_ICA: `artifacts/front-DXN_ICA-192.168.1.38-20261023-123909-final.zip`; API compilada `http://192.168.1.38:8081/api/v1/`; SHA-256 `57D91A605DB942FC259B4B22A0D519AA5DFF00583C6BA24A8458332FE813ADA7`.
- DXNCOMAS: `artifacts/front-DXNCOMAS-192.168.18.47-20261023-123909-final.zip`; API compilada `http://192.168.18.47:8081/api/v1/`; SHA-256 `1E4C2F5DEE9A72825FF24BE4F12F61E375D4C45A2B3E6E95B2B5CD9CC10344CE`.
- Ambos incluyen únicamente frontend compilado bajo `web/` y README. Copiar el contenido de `web/` a la raíz del sitio web correspondiente. No incluyen API ni SQL; no se desplegaron al servidor.
- Verificado que cada bundle incluye su propia URL de API, excluye la IP del otro destino, y que ambos ZIP contienen `web/index.html` y README.
- `npm run build:vercel` completó para ambos. Vite muestra la advertencia preexistente de bundle JavaScript grande (~4.9 MB sin comprimir). El build `build:vercel` no ejecuta TypeScript; el `typecheck` del frontend aún reporta errores preexistentes no relacionados con este empaquetado.
## Despliegue solicitado y paquetes regenerados — 2026-10-23

- El usuario confirmó que el responsable SQL aplicó los scripts 01, 02 y 03 en DXN_ICA y DXNCOMAS. No se ejecutó ni modificó SQL.
- Los ZIP completos con sufijo `20261023-140516-final` no son archivos ZIP válidos. No usarlos. La carpeta COMAS de esa salida también tiene `Ecommerce.Api.runtimeconfig.json` vacío/corrupto; no usar esa carpeta ni el ZIP `20261023-140516-repacked`.
- Se reconstruyeron desde el árbol de trabajo actual con `scripts/deploy/prepare-server-new.ps1`, y ambos pasaron `verify-package.ps1` para URLs, CORS, .NET 7, Windows x64, IIS, configuración separada e impresión:
  - ICA: `artifacts/deploy-192.168.1.38-20261023-rebuild2-final.zip`. SHA-256: `E5E4667758376F3E2C8FBF50AD925915192AFA179EDC40E6940E7B1E95F114DC`.
  - COMAS: `artifacts/deploy-192.168.18.47-20261023-rebuild2-final.zip`. SHA-256: `8DC90545059F230BC34CBF83D58CCC63D834486F98C5191798590CE6798E123C`.
- Los paquetes nuevos aún no se copiaron a los servidores. Desde este equipo no hubo conexión a los puertos 445, 5985, 5986, 22, 21, 3389, 8080 ni 8081 de `192.168.1.38` o `192.168.18.47`; reanudar cuando el equipo tenga ruta de red/VPN y canal autorizado hacia ambos destinos.
- En COMAS, el `ConnectionStrings:DefaultConnection` del `appsettings.json` del servidor figuraba vacío en la última revisión. El paquete conserva ese archivo. La API puede publicarse cuando haya conectividad, pero el inicio de sesión seguirá dependiendo de que el responsable SQL entregue la cadena y cuenta autorizadas y de configurarlas en el servidor.

## Frontend Pago Varios para COMAS e ICA — 2026-10-24

- COMAS: `artifacts/front-DXNCOMAS-192.168.18.47-20261024-135051-final.zip`. API compilada `http://192.168.18.47:8081/api/v1/`. SHA-256: `82FE8C81E5D488476D51307044AEDA4228D1B015A4CCFDC244AB6837669F68CA`.
- ICA: `artifacts/front-DXN_ICA-192.168.1.38-20261024-135051-final.zip`. API compilada `http://192.168.1.38:8081/api/v1/`. SHA-256: `ECB5CA366504D4A9BAD9950FF60D06882163E6A9416DB4E830E1D80A2D34615C`.
- Incluyen el frontend actual con el formulario desplazable y las acciones de Pago Varios fuera de la zona de desplazamiento en escritorio; en móvil el contenido se apila y permite desplazarse. El modal se verificó previamente con datos simulados en 1366×600, 1280×500, 1024×400 y 390×640.
- Ambos ZIP contienen únicamente `web/` y README. Respaldar la web actual y copiar el contenido de `web/` a la raíz del sitio correspondiente; recargar con Ctrl+F5. No requieren actualizar API, SQL, extensión ni agente por esta corrección.
- `npm run build:vercel` pasó para ambos con la advertencia existente de bundle grande. La API activa de cada bundle coincide con su destino y no aparece la IP del otro; se comprobaron assets del index, `web.config` de IIS, la corrección compilada y la consistencia del token de impresión. Los 10 archivos de cada ZIP se leyeron y sus SHA-256 coincidieron con los originales. Registro: `artifacts/front-pago-varios-20261024-135051-verification.json`.
- El build completo conserva los 272 errores TypeScript preexistentes comprobados en el trabajo del modal. No se repitió el typecheck al empaquetar el mismo código. Los paquetes se generaron localmente; no se desplegaron ni se ejecutó SQL. Contienen el token de impresión del frontend: transferir solo a destinos autorizados.

## Build completo con SQL de ConceptoOBS — 2026-10-26

- ICA: `artifacts/deploy-192.168.1.38-20261026-final-final.zip`. SHA-256: `DAEED8984294BC9D1BCCC633020C37B36806A98D42A47938C3CFAEE3C2C52845`.
- COMAS: `artifacts/deploy-192.168.18.47-20261026-final-final.zip`. SHA-256: `A32B7B5B12C2104F7DF86046C7463EA22B97769D68AB7C522995809CCEAB683C`.
- Ambos son paquetes completos con frontend, API .NET 7 para Windows x64, extensión, agente, plantilla segura de configuración y SQL. Cada frontend/API quedó compilado para su destino; se verificaron URLs, CORS, exclusión de la IP contraria, runtime, configuración conservada, agente y coincidencia exacta de los scripts SQL.
- Incluyen `sql/20261026_listaNotaPedido_web.sql` para que el responsable SQL lo revise y aplique por separado en `DXN_ICA` o `DXNCOMAS`, según el paquete. Actualiza `dbo.listaNotaPedidoWEB` para devolver `ConceptoOBS` y conserva el procedimiento del escritorio. También se conserva `sql/20261020_optimizacion_listados/` con sus instrucciones y reversión.
- No se ejecutó SQL, no se modificaron bases de datos ni se desplegaron los ZIP. El paquete contiene el token compartido de impresión; transferirlo solo por canales autorizados. COMAS continúa dependiendo de que el responsable SQL entregue y configure la conexión válida del servidor.
- Compilaciones completadas. Vite mantiene la advertencia existente por el tamaño del bundle; la publicación de API termina con advertencias de análisis ya presentes.

## Builds completos con actualización Pago Varios — 2026-10-26

Estos paquetes reemplazan los builds `20261026-final-final` anteriores e incluyen el cambio para que `YAPE/EFECTIVO` y `YAPE` usen BCP por defecto en Pago Varios.

- ICA: `artifacts/deploy-192.168.1.38-20261026-pago-varios-final-final.zip`. SHA-256: `8B4010560360F5D30BAC3D0D6104EE88FBF63D311F3187CFD83434D64633F70E`.
- COMAS: `artifacts/deploy-192.168.18.47-20261026-pago-varios-final-final.zip`. SHA-256: `584D90FBCD89960BD2B0316DC045138B6497E84FFB8442D01D787FE1F4192061`.
- Incluyen frontend, API .NET 7 para Windows x64, extensión, agente y los scripts SQL informativos: `20261026_listaNotaPedido_web.sql` y la carpeta `20261020_optimizacion_listados/`. Ambos ZIP pasaron `verify-package.ps1` para sus destinos respectivos.
- Se generaron localmente; no se desplegaron ni se ejecutó SQL. Los paquetes contienen el token compartido de impresión: transferirlos solo por canales autorizados.

## Builds completos con cantidad IOC — 2026-10-29

- ICA: `artifacts/deploy-192.168.1.38-20261029-ioc-final.zip`. SHA-256: `CD44251737961DE7D8D9942AD4B7B50AF2C862ACB0F5862FC2ED4E7EFCB608E8`.
- COMAS: `artifacts/deploy-192.168.18.47-20261029-ioc-final.zip`. SHA-256: `556F89A379158379BD8784AF7B632B7EB8E9A6B176DB38A75C0F71FBAC9ACCF2`.
- Incluyen el frontend actual, API .NET 7 para Windows x64, extensión, agente de impresión y scripts SQL informativos. Los paquetes pasaron `verify-package.ps1` para su destino y se verificó el contenido de sus 113 archivos contra las carpetas de origen.
- Vite compiló con la advertencia existente de tamaño de bundle. El frontend se compiló con `build:vercel`, que no ejecuta el typecheck; este registra errores preexistentes. No se desplegaron paquetes ni se ejecutó SQL. Contienen el token compartido de impresión y deben transferirse solo a destinos autorizados.

## Backend solamente para ICA y COMAS — 2026-10-29

- ICA: `artifacts/backend-ICA-20261029-133026.zip`. SHA-256: `CEEBF381D652FC0EF68D7C12244D0DCF7657F1C5F3BCBCD71264D51B2AB07D84`.
- COMAS: `artifacts/backend-COMAS-20261029-133026.zip`. SHA-256: `05DB8E65473FA4F753409DE62BB8005AB1455829BA7969A0D6EBDB012F13905D`.
- Ambos contienen la misma API actual publicada con SDK 7.0.410 para .NET 7 y win-x64, junto con instrucciones específicas por sede; no incluyen archivos `appsettings*.json`. Se verificaron los 69 archivos de cada ZIP contra su carpeta de origen. Conservar la configuración existente del servidor al instalar.
- No se modificó la consulta de proveedores, no se desplegó ni se ejecutó SQL. El HTTP 500 requiere el detalle de la excepción en producción; volver a compilar no garantiza corregirlo.

## Backend proveedores compatible con SQL Server 2008 — 2026-10-29

- ICA: `artifacts/backend-ICA-20261029-proveedor-sql2008.zip`. SHA-256: `49A5FA6321B5E14EA124211B2A220ACA349D06A01F38D032AC4A9607BF08C5BD`.
- COMAS: `artifacts/backend-COMAS-20261029-proveedor-sql2008.zip`. SHA-256: `A6B21F8D1DB5E61C64D21B93C8BFF83C4045B8E7FBB869D1C5C3F852F4AF77D6`.
- Sustituyen los paquetes de backend `20261029-133026`: el listado de proveedores usa `ROW_NUMBER()` en lugar de `OFFSET/FETCH`. La consulta y su script de referencia pasaron el analizador de sintaxis SQL Server 2008; no se probaron contra el servidor de produccion.
- Backend .NET 7 para win-x64; cada ZIP paso verificacion de contenido, 69 archivos y exclusion de appsettings. Publicar el contenido de `api/` conservando la configuracion del servidor. No requiere modificar SQL; no se ejecuto SQL ni se desplego.

## Backend XML y CDR local — 2026-10-30

- COMAS: `artifacts/backend-COMAS-20261030-cpe-local.zip`, SHA-256 `A7199DF7E0D6B2D53D41F0B93206707806ABC877E54DB7CC785FBA3A4D55A8CC`.
- ICA: `artifacts/backend-ICA-20261030-cpe-local.zip`, SHA-256 `5DD275BE59FBE656642521482C992907FB0BC5503B3DA2850A1B8A1202C188BB`.
- API .NET 7, win-x64, mismo backend para ambas sedes. Se verificaron los 70 archivos de cada ZIP contra sus carpetas mediante SHA-256, la presencia de web.config y la ausencia de appsettings. Se conserva la configuración existente de cada servidor.
- Incluyen almacenamiento local de XML/CDR y correo compatible con referencias locales y enlaces anteriores. La prueba local de almacenamiento y lectura de adjuntos pasó; no se probó una emisión o correo real. Detalles en `docs/cpe-almacenamiento-local.md`.
- El paquete se preparó localmente; no se desplegó ni se ejecutó SQL. Cada sede debe mantener y respaldar su carpeta `LocalMedia:RootPath` y conceder permisos a la identidad IIS de su API. Después de instalar verificar con una factura nueva y su correo.

## Builds completos ICA y COMAS — 2026-11-02

- ICA: `artifacts/deploy-192.168.1.38-20261102-actualizado-con-sql-final.zip`. SHA-256: `BC510635B321A0E968DDC4477FA1D2F4F5159257DBC25B04351AB15DA7C3AB09`.
- COMAS: `artifacts/deploy-192.168.18.47-20261102-actualizado-con-sql-final.zip`. SHA-256: `22C5B2A7DE531A82CC810A90E0BD345C485160400C9B6FD72546BD6935E561A4`.
- Incluyen frontend, API .NET 7 para Windows x64, extensión y agente, con los cambios presentes en los directorios de trabajo, incluidos cambios de productos, resumen PVS y extensión aún no confirmados en Git. El frontend se compiló con `build:vercel`, sin ejecutar el typecheck completo; persisten errores TypeScript anteriores y advertencias de tamaño de bundle. La publicación de la API presentó advertencias preexistentes. La verificación de guardado de productos pasó.
- Cada paquete pasó `verify-package.ps1` y se compararon sus 119 archivos con la carpeta de origen por SHA-256. Se verificaron destinos, CORS, .NET 7, impresión y exclusión de `api/appsettings*.json`, medios y llaves. Conservar la configuración, medios y llaves propios de cada servidor. Los ZIP contienen el token compartido de impresión y deben circular solo entre destinos autorizados.
- La carpeta `sql/posterior-build-20261029/` contiene los cinco scripts posteriores al build del 29/10 y sus indicaciones. El responsable SQL debe comprobar el estado de cada base y aplicar únicamente lo necesario. El parche de facturas y el procedimiento completo corregido son alternativas. Se conservan también los SQL anteriores de optimización y ConceptoOBS; `04_reversion.sql` no se ejecuta durante la instalación.
- Preparados localmente; no se desplegaron paquetes ni se ejecutó SQL. Se desconoce la versión realmente instalada en cada sede. Verificar procedimientos y configuración en cada destino antes de publicar y probar las funciones en su entorno.

## Frontend informe final por HTTP — 2026-11-03

- ICA: `artifacts/front-ICA-20261103-095914-informe-final.zip`, SHA-256 `F0F060F58152A53EA508E83DDC566BEA91A3BEB1FABE4E56C625EB84B4C0DA2D`; API `http://192.168.1.38:8081/api/v1`.
- COMAS: `artifacts/front-COMAS-20261103-095914-informe-final.zip`, SHA-256 `0CF3C7B77FC40BBC1F9AB962418FC398C353DB8904F276D6D0F3E178499C4198`; API `http://192.168.18.47:8081/api/v1`.
- Sustituyen el uso de `crypto.randomUUID()` al abrir ingresos adicionales y agregar movimientos del informe final por identificadores temporales locales. Incluyen el frontend completo presente en el workspace, incluidos cambios preexistentes sin confirmar; verificar compatibilidad con API y SQL instalados antes de publicarlos.
- Ambos builds Vite terminaron correctamente, con la advertencia existente de tamaño. Pasaron las comprobaciones existentes del informe y se verificaron integridad ZIP, assets, URL y token del agente; no se ejecutó typecheck completo ni una prueba del informe en el navegador de producción.
- Cada ZIP contiene `web/` y un README. Respaldar la web del destino, copiar el contenido de `web/` a su raíz IIS, recargar con Ctrl+F5 y probar apertura del informe con ingresos adicionales y agregar un movimiento. No se desplegó ni se ejecutó SQL. Los ZIP contienen el token del agente y deben compartirse únicamente con personal autorizado.

## Descargas mediante agente — 2026-11-03

- ICA: `artifacts/descargas-agente-ICA-20261103-103717.zip`, SHA-256 `7DB06BB35D529AC667A947AD4315472A541CA9873081951FC353B90377B70D45`.
- COMAS: `artifacts/descargas-agente-COMAS-20261103-103717.zip`, SHA-256 `8A429501808961A515A0FF5E8FB0F7AC9143B6FB81CFBEC483F2763057DEC7BC`.
- Incluyen frontend completo del workspace y código `agente/src` para actualizar un agente existente, conservando su configuración y token. Actualizar primero el agente en cada PC, verificar que `/health` indique `fileSaving: true` y luego publicar la web respaldando ambas versiones. Los paquetes contienen token y se deben transferir solo a personal autorizado.
- Archivos guardados en `C:\DNX\Descargas`, sujetos al límite `maxPdfBytes`, sin sobrescribir; carpeta compartida según permisos locales. Cubren comprobantes, reportes, exportaciones y guías; las descargas desde controles del visor de Chrome no pasan por el agente. Ver `sgo_dnx_frontend/docs/descargas-agente.md` y el README del agente.
- Doce pruebas del agente pasaron (incluidas autenticación, origen y guardado real HTTP en carpeta temporal), junto con validaciones del informe final y XML GRE. Vite compiló ambos destinos; se verificaron integridad de ZIP, archivos, URLs, token y código de agente. Typecheck reporta errores preexistentes y no se verificaron los flujos en navegador de producción. Builds no desplegados y SQL sin cambios; probar primero en una PC y comprobar permisos e impresión.

## Frontend contraste de notificación de descargas — 2026-11-03

- ICA: `artifacts/front-toast-descarga-ICA-20261103-111446.zip`, SHA-256 `E75B3BD2024ED11B3B9790260E5792ABC6B7884C932AF00FFAB402BCBD18DE2C`.
- COMAS: `artifacts/front-toast-descarga-COMAS-20261103-111446.zip`, SHA-256 `04702C951BAD5CB1E1B3570FBF94C70BA2AEF2E6A13797730F196D0AFE480E9B`.
- El guardado por agente utiliza el componente compartido AppToast para los mensajes de éxito y error, con fondo visible. Se generó el frontend completo del workspace y se verificaron ZIP, activos, URLs y token. Ambos builds Vite pasaron con advertencia de tamaño; no se hizo prueba visual en producción. Los paquetes contienen token y solo deben distribuirse a personal autorizado.
- Se necesita el agente de descargas actualizado descrito arriba; esta corrección no modifica el agente, API ni SQL. Respaldar la web, comprobar compatibilidad con API y SQL instalados, copiar `web/` al sitio IIS de la sede y recargar con Ctrl+F5. No se desplegaron los paquetes.

## Botón Ver carpeta — 2026-11-03

- ICA: `artifacts/ver-carpeta-ICA-20261103-112020.zip`, SHA-256 `A8FBFD2023246A54A060A6F37D835BF88A4BBE71484C98CBFCCBF0DE509CB42E`.
- COMAS: `artifacts/ver-carpeta-COMAS-20261103-112020.zip`, SHA-256 `58B65D1A717BA307366CFE118FF2BB2885856AC3B49114E6707E12746F74004C`.
- La confirmación de guardado incorpora un enlace `dnxdescargas://abrir`. El instalador incluido debe ejecutarse una vez por cada usuario de Windows de cada PC; registra el protocolo solo en HKCU y copia un VBS que abre exclusivamente la carpeta fija `C:\DNX\Descargas`. Chrome puede pedir confirmación. No actualiza ni reinicia el servicio y requiere el agente de descargas instalado anteriormente.
- En el equipo de desarrollo se instaló para el usuario actual y se confirmó que al invocar el protocolo Windows abre la carpeta esperada. Una prueba aislada confirmó el enlace del toast. No se probó todavía el clic completo desde Chrome de producción; ambos builds Vite y la verificación de ZIP, destinos, scripts y token pasaron. Los ZIP contienen el frontend completo del workspace y el token: verificar compatibilidad con la API instalada y distribuir solo a personal autorizado. No se desplegó en sedes ni se modificó SQL.

## Builds completos COMAS e ICA — 2026-11-04

- COMAS: `artifacts/deploy-COMAS-20261104-pdt-con-sql.zip`, SHA-256 `299BB4A5D7F51304FB52743D63B55F16EB0183C032C9BF146DF52FF62B2283CB`, web `http://192.168.18.47:8080` y API `http://192.168.18.47:8081/api/v1`.
- ICA: `artifacts/deploy-ICA-20261104-pdt-con-sql.zip`, SHA-256 `DA351EEAB8BCE399E5F3E4A2B92873FBDF1A47022A43CB8813A0B6E32A6106C9`, web `http://192.168.1.38:8080` y API `http://192.168.1.38:8081/api/v1`.
- Ambos contienen el árbol de trabajo actual, frontend Vite, API .NET 7 win-x64, extensión y agente, y SQL para revisión. PDT muestra Documento relacionado después de Estado también en Excel. El módulo de almacén queda disponible solo en desarrollo; no se registra su ruta ni su entrada de menú en el build de producción.
- `sql/20261104/` contiene el procedimiento de permisos por área/usuario y la instalación condicional del procedimiento heredado `reporteVentaCompania` si no existe. La API necesita el procedimiento de permisos actualizado para la pantalla de perfiles; el responsable debe respaldar Indicador y la definición actual, revisar duplicados y los permisos efectivos, y aplicar en cada base solo después de comparar. El script del reporte no sobrescribe una versión existente; la referencia usa TOP 2 sin orden. La sintaxis exterior de ambos scripts pasó ScriptDom SQL 2008; no se ejecutaron ni probaron en una base.
- Se incluyen `sql/dependencias-20261102/` con el LEEME de dependencias anteriores, `sql/20261020_optimizacion_listados/` y `sql/20261026_listaNotaPedido_web.sql`. El responsable debe verificar qué está instalado en cada destino y aplicar solo lo requerido; los scripts alternativos y de reversión no se ejecutan por rutina. No se confirmó el estado actual de las bases.
- Ambos ZIP pasaron `verify-package.ps1` y se cotejaron sus 129 archivos con los originales. Se comprobó ausencia de la vista de almacén en el bundle, presencia de Documento relacionado, SQL y configuración de cada destino. Compilaron con `build:vercel` y `dotnet publish` .NET 7; persisten advertencias y el typecheck completo tiene errores preexistentes. No se hicieron pruebas funcionales contra SQL de destino, no se ejecutó SQL y no se desplegaron los paquetes. No contienen `api/appsettings*.json`; conservar configuración, medios y llaves del servidor. Incluyen token del agente de impresión: transferir únicamente a destinos autorizados.

## Builds completos ICA y COMAS: remitente de correo — 2026-11-06

- ICA: `artifacts/deploy-ICA-20261106-correo-con-sql.zip`, SHA-256 `7B2BEB76758E6D222A494FD441FC18665E013ABF036BC7CD3EB45E355CFF1D36`. Web `http://192.168.1.38:8080`, API `http://192.168.1.38:8081/api/v1`.
- COMAS: `artifacts/deploy-COMAS-20261106-correo-con-sql.zip`, SHA-256 `4C131BDD297D24D5067378143DAE84494B6098CC2D7723F78AC7D77002B6C075`. Web `http://192.168.18.47:8080`, API `http://192.168.18.47:8081/api/v1`.
- Incluyen el árbol de trabajo actual, frontend, API .NET 7 win-x64, extensión y agente; el remitente de comprobantes usa la sede recibida y POS la envía. Sin sede usa el nombre configurado en el servidor. Si el cliente de correo o SMTP modifica el nombre visible, verificarlo con un envío real después de instalar.
- Se conservan los SQL informativos del paquete completo del 2026-11-04; el cambio de correo no requiere SQL. El responsable debe comprobar las dependencias instaladas antes de actualizar. No se ejecutó SQL ni se desplegó en las sedes.
- Ambos paquetes pasaron `verify-package.ps1`, la prueba de integridad y la comparación SHA-256 de sus 129 archivos contra las carpetas de origen. Compilación Vite y publicación .NET exitosas con advertencias; el typecheck completo registra errores existentes. No se realizó un envío real de correo. Conservar appsettings, medios y llaves de cada servidor; los ZIP contienen el token del agente y deben compartirse solo con personal autorizado.

## Kardex en base local DXNCOMAS0611 — 2026-11-09

- A solicitud del usuario, se comentaron las escrituras directas sobre Kardex en seis procedimientos de la base local `DXNCOMAS0611` configurada en el backend. Los SQL aplicados y las definiciones anteriores se guardaron en `scripts/sql/kardex-dxncomas0611-20261109/`; el detalle está en `docs/procedimientos-web.md`.
- Se aplicaron y verificaron en una sola transacción. No se realizaron pruebas funcionales de ventas o productos, ni se aplicaron cambios en las bases de las sedes. Antes de reutilizar los SQL, comparar las definiciones instaladas y revisar dependencias y diferencias locales.

## Backend Pago Varios para ICA y COMAS — 2026-11-20

- ICA: `artifacts/backend-ICA-20261120-pago-varios.zip`, SHA-256 `C49EB1B88B3812E1AA1409C2DDF6942E9EC4E05170EAE05AC1D49F581E257EBD`.
- COMAS: `artifacts/backend-COMAS-20261120-pago-varios.zip`, SHA-256 `621D5E3097F5CF99FE72BA7CADA146ECC42B2207F2017ABE299EA578A39B1DC4`.
- API completa del workspace con listado y contador de Pago Varios que usan únicamente `usplistarPagoVariosWEB`. Publicada con SDK 7.0.410 para .NET 7, win-x64 y framework-dependent; compilación exitosa con advertencias. No incluye frontend ni SQL.
- Se verificó integridad y SHA-256 de cada archivo de ambos ZIP contra la publicación, y que no incluyan `appsettings`. Cada sede debe respaldar su API y conservar sus configuraciones, medios y llaves. Verificar compatibilidad con los procedimientos instalados antes de actualizar; no se probaron las bases ni se desplegaron los paquetes.
- La carpeta intermedia local `artifacts/pago-varios-20261120-publish/` incluye los appsettings del entorno de desarrollo: no distribuirla. Solo entregar los ZIP verificados.

## Frontend para ICA y COMAS — 2026-11-20

- ICA: `artifacts/frontend-ICA-20261120-pago-varios.zip`, SHA-256 `3C024DA78A3FC82D289FA23B4B3A5EC2C923902EECABE425F26703CB2F971A76`; API `http://192.168.1.38:8081/api/v1`.
- COMAS: `artifacts/frontend-COMAS-20261120-pago-varios.zip`, SHA-256 `C6164DEA5CEBB9C636A4698A74B26E0E6194BD46468399FBA8CF1083DD3527F4`; API `http://192.168.18.47:8081/api/v1`.
- Incluyen el frontend completo del workspace y un instructivo por sede. Compilación `build:vercel` exitosa con advertencia de tamaño; no se ejecutó el typecheck completo. Se verificaron archivos, integridad, URL de API, token compartido del agente e inclusión de `web.config`. Contienen el token de impresión: distribuir solo a personal autorizado.
- Respaldar la web existente y comprobar compatibilidad con API y SQL instalados antes de publicar. No se desplegó ni se probó en las sedes; la corrección de Pago V requiere el backend correspondiente de la sección anterior.

## Builds completos de ICA y COMAS — 2026-11-20

- ICA: `artifacts/deploy-ICA-20261120-completo-pago-varios.zip`, SHA-256 `359E1504B40C6EEFE0A16F399E59C7D62D42C5BA5646ACF8AFC7275B19926597`.
- COMAS: `artifacts/deploy-COMAS-20261120-completo-pago-varios.zip`, SHA-256 `131712CCF78A4AA0B643BEBCB530646EBE8215D4A5801936DBE71BB59CBAB260`.
- Cada ZIP reúne los builds de frontend y API anteriores, extensión, agente, plantilla de configuración por sede y SQL históricos para revisión. `verify-package.ps1` y la prueba de integridad pasaron en ambos; se verificaron destinos, CORS, .NET 7, IIS, token, SQL incluido y ausencia de appsettings de API. Incluyen token de impresión; transferir solo a personal autorizado.
- Antes de actualizar, respaldar web y API y conservar configuración, medios y llaves de cada servidor. El responsable SQL debe verificar dependencias y versiones instaladas; los scripts históricos no se ejecutan automáticamente. No se ejecutó SQL ni se desplegó ni probó en las sedes. Los builds Vite se hicieron sin typecheck completo y dejaron advertencias de tamaño.

## Build completo COMAS con scripts — 2026-11-24

- `artifacts/deploy-COMAS-20261124-completo-final.zip`, SHA-256 `67B76BADB3F74367963C2F631A04CE8FB926606553213891BDF40D8FF0D6804C`.
- Reúne frontend, API, extensión y agente ya compilados el 20/11 con los SQL históricos de los builds y los dos SQL preparados para Kardex y saldos. No incluye scripts adicionales de comprobación ni ejecuta SQL. Los archivos históricos se entregan para que el responsable aplique únicamente los necesarios; el procedimiento de nota de crédito puede afectar al escritorio.
- Mantener la configuración, medios y llaves de la sede; el ZIP incluye el token de impresión. No se desplegó ni se probaron las bases o flujos de negocio con este paquete.

## Prueba de scripts en DXNCOMAS2411 — 2026-11-24

- A solicitud del usuario se probaron los 14 archivos SQL de `deploy-COMAS-20261124-completo-final.zip` en la base local `DXNCOMAS2411` de `localhost\SQLEXPRESS01`. Cada archivo se ejecutó en una transacción independiente que se revirtió; los 14 terminaron sin errores SQL. Resultado: `artifacts/resultado-sql-dxncomas2411-20261124.json`.
- Se confirmó después que `InventarioSaldoInicial` sigue sin existir y las fechas de modificación de los seis procedimientos de Kardex permanecen sin cambios. Algunos scripts condicionales no ejecutan su rama de creación cuando el objeto ya existe; no se ejecutaron procedimientos de negocio ni se probó el servidor de producción. La prueba no aplica los cambios permanentemente ni certifica el funcionamiento de ventas, stock, Kardex o el escritorio.

## Builds completos ICA y COMAS: almacén y SQL ordenado — 2026-11-24

- ICA: `artifacts/deploy-ICA-20261124-almacen-sql-ordenado.zip`, SHA-256 `0D9493FB69DAD7F81CA536A204BE9ADE1DBA9310E4D6CD3F4EC402348997F387`.
- COMAS: `artifacts/deploy-COMAS-20261124-almacen-sql-ordenado.zip`, SHA-256 `9AE57CCF4626D5B8CBF2B1F315AE88872A9DFC3FFBB255157F8B4B823694F5A2`.
- Incluyen frontend y API actuales compilados, extensión, agente y SQL con `sql/ORDEN.md`. No incluyen appsettings de API; conservar configuración, medios y llaves del destino. El token del agente es confidencial. La apertura/cierre de almacén usa procedimientos existentes y no se ha probado mediante escrituras de negocio.
- `20261124_inventario_saldo_inicial_sql2008.sql` reemplaza THROW por RAISERROR y RETURN para soportar SQL Server 2008; la sintaxis de los SQL del paquete COMAS pasó el parser TSql100. Los scripts históricos son condicionales: aplicar únicamente los que correspondan y no usar juntos las alternativas de facturas por rutina. El script de seis procedimientos Kardex solo se incluye para COMAS; falta adaptarlo y validarlo para ICA.
- Se verificaron integridad, archivos compilados, destino, token y .NET 7. No se ejecutaron estos paquetes en SQL ni se desplegaron en las sedes. La publicación compiló con advertencias; el typecheck general mantiene errores fuera de almacén y la función de apertura/cierre no tuvo una prueba de escritura.

## Inventario en servidores independientes — configuración

La API admite `InventarioVistaPrevia:Modo` con `Local` (predeterminado, dos nombres de base en el servidor principal) o `Conexion` (dos cadenas separadas `ConnectionStrings:InventarioComas` e `InventarioIca`). La plantilla de despliegue incluye los campos vacíos; no reemplazar los appsettings ni guardar credenciales en los ZIP. El cambio requiere publicar esta versión de la API, configurar conexiones y acceso de red entre sedes; no requiere cambios SQL. Ver [inventario valorizado](inventario-permanente-valorizado.md).

## Builds ICA y COMAS con SQL de la sesión — 2026-12-01

- ICA: `artifacts/deploy-ICA-20261201-back-front-sql.zip`, SHA-256 `0C93B09D5AF277BA8CC70D1E9F8F8BF3C29ADD9833391C1CF9030CF98F1094ED`.
- COMAS: `artifacts/deploy-COMAS-20261201-back-front-sql.zip`, SHA-256 `00F3A325434B358CFCDCE3FE131AE9EF8A15E8107D75A18B689A232B30B0826D`.
- API .NET 7 win-x64, frontend para cada sede, extensión, agente y SQL. Sin `api/appsettings*.json`; conservar los del servidor. Los paquetes contienen el token del agente y deben compartirse solo con personal autorizado.
- En `sql/20261130-sesion` se entregan los tres scripts web preparados pero no instalados. El responsable SQL debe revisar dependencias y aplicar lo que corresponda; los SQL históricos son de referencia. No se desplegó ni ejecutó SQL en las sedes. La reversión reproduce la regla de escritorio con los riesgos descritos en `docs/anulacion-documentos.md`. Se sustituyó `THROW` por `RAISERROR` para SQL Server 2008; no usar el ZIP temporal anterior.
- Los tres scripts superaron TSql100 sin ejecutar escrituras. Las compilaciones y `verify-package.ps1` terminaron correctamente; se compararon los 119 archivos de cada ZIP por SHA-256 y se ejecutaron las comprobaciones de anulación y puntos. Vite compiló con advertencias. El typecheck completo falla con 248 errores de TypeScript existentes, registrados en `artifacts/typecheck-20261201-sesion.log`. No hubo pruebas funcionales de negocio, impresión, OSE ni conexión a las bases de destino.

## Builds completos ICA y COMAS — 2026-12-04

- ICA: `artifacts/deploy-ICA-20261204-back-front-sql.zip`, SHA-256 `70FADEAB2C950F5331AA7A0FE480708A5EB5629E9F97ED5B99A7B173ED9D727A`. Web `http://192.168.1.38:8080`.
- COMAS: `artifacts/deploy-COMAS-20261204-back-front-sql.zip`, SHA-256 `94E3CBCF80766A4D23C2F2CCC5BD629A6D853A9A8A48A43CCE1A24FEB3F532E0`. Web `http://192.168.18.47:8080`.
- Cada paquete incluye frontend y API .NET 7 del workspace, extensión de producción y agente de impresión, además de SQL histórico y `sql/20261203-04/`. El indicador del 03/12 se prepara desactivado; la consulta de esa fecha es solo referencia. El procedimiento del 04/12 es opcional para la API, que conserva una consulta alternativa si no existe. Se adaptaron ambos SQL de notas de crédito a sintaxis SQL 2008 y los tres pasaron TSql100; no se ejecutaron ni se confirmó su estado en las sedes. El responsable SQL debe revisar y respaldar antes de aplicar lo que corresponda.
- Ambos builds y `verify-package.ps1` pasaron; se cotejaron por SHA-256 los 123 archivos de cada ZIP y se comprobó su integridad. Las 12 pruebas del agente pasaron. Vite y la API presentaron advertencias; no se ejecutó el typecheck completo ni se probaron flujos reales o impresión en las sedes.
- No se desplegaron en servidores ni se ejecutó SQL. Respaldar web y API, conservar appsettings, medios y llaves, y actualizar la extensión y agente por estación conservando su configuración y verificando el token de la web. Los ZIP contienen el token y se deben transferir solo a personal autorizado.

## Frontend: fecha en copias de tickets — 2026-12-04

- ICA: `artifacts/frontend-ICA-20261204-ticket-fecha.zip`, SHA-256 `2164CBDF9D6E91B9A95D72E2A85CA1B9671AF3947989C7221DED1AFD05F9F1C4`.
- COMAS: `artifacts/frontend-COMAS-20261204-ticket-fecha.zip`, SHA-256 `76DECA0535E8B42BE530534D370155137DB244270EC085F209AE54EB5342D62D`.
- Build desde `0818537` con únicamente la corrección de la fecha de ticket; no incluye los cambios en curso del formulario de guía. Usa `NotaFecha` de la venta para el texto y QR de la copia, y avisa si falta fecha u hora. La fecha de la nota podría diferir del CPE histórico, cuya fecha y hora no se reciben en la consulta actual; contrastar con el XML cuando corresponda.
- Pasaron las pruebas de formato, ESLint sin errores (cuatro advertencias existentes), la compilación Vite y las comprobaciones de integridad, 8 archivos, direcciones y token. No se ejecutó typecheck completo ni se probó con comprobantes reales o impresoras de las sedes. Ambos ZIP contienen el token de impresión y solo deben compartirse con personal autorizado.
- Son actualizaciones únicamente de web, no desplegadas. Respaldar el sitio IIS y copiar el contenido de `web/`; conservar backend, configuración, medios y llaves. Probar boleta y factura antiguas, impresión, descarga y QR. No se ejecutó SQL.

## Frontend de consulta DNI/RUC — 2026-12-05

- Se prepararon artifacts/frontend-COMAS-20261205-ticket-fecha-consulta.zip y artifacts/frontend-ICA-20261205-ticket-fecha-consulta.zip partiendo de los ZIP de fecha de ticket del 04/12. Se incorporó VITE_API_DOCUMENTO al archivo JavaScript de cada paquete y se actualizó su README. Se conservó el resto de archivos y direcciones de cada sede.
- Se validaron la integridad del ZIP, la sintaxis del JavaScript y que el único cambio funcional respecto del paquete original corresponda al token de consulta. No se comprobó el token contra APIsPerú ni se desplegaron los paquetes.
- La consulta sigue enviándose desde el navegador y el token es visible en la web publicada. Los ZIP contienen tokens y deben compartirse únicamente con personal autorizado.

## Build COMAS con SQL desde el 01/12 — 2026-12-07

- Se preparó artifacts/deploy-COMAS-20261207-back-front-sql.zip para web 192.168.18.47:8080 y API 192.168.18.47:8081/api/v1. SHA-256 68FEA3322C0380B4139BE90F15190385B75AD635637DB925EBEB173DBC340C69.
- Contiene frontend y API actuales, SQL del 03 al 05 de diciembre y el procedimiento de reversión modificado el 01/12. El SQL/LEEME describe orden y propósito. Son scripts para revisión, sin confirmación de ejecución en las sedes; no se realizó ninguna escritura en SQL.
- Compilación Vite y publicación .NET 7 correctas, con advertencias. Pasaron verificación inicial del paquete, integridad del ZIP final, destino, inclusión de token de consulta y análisis SQL Server 2008 de los seis scripts. No se comprobó el token contra el proveedor, ni se probó o desplegó el paquete en la sede. El PDF/XML de guías es preliminar.
- El ZIP contiene tokens en el frontend, por lo que debe compartirse con personal autorizado. No contiene appsettings de API. Conservar los de la sede, medios y claves Data Protection. Respaldar antes de actualizar.

- Actualización posterior: artifacts/deploy-COMAS-20261207-back-front-sql-depositos.zip incorpora el nuevo orden del formulario de Depósitos Centros y reemplaza el ZIP COMAS anterior para esta entrega. SHA-256 8F8D05048F92634CC2A7B745B120FA6E4765269E708D59BB0C0899EA8A9990DD. Se recompiló frontend con el destino y tokens de COMAS, se verificaron el ZIP y los seis SQL. API y SQL son los del paquete anterior. No se desplegó ni se probó contra la base de la sede.

## Builds COMAS e ICA con Depósitos Centros — 2026-12-07

- COMAS: artifacts/deploy-COMAS-20261207-back-front-sql-depositos.zip, SHA-256 8F8D05048F92634CC2A7B745B120FA6E4765269E708D59BB0C0899EA8A9990DD, API 192.168.18.47:8081.
- ICA: artifacts/deploy-ICA-20261207-back-front-sql-depositos.zip, SHA-256 6F29865CEBBECB26FD37B02C56BC9C809F37BE13A797C387FA80C8B9CCEB770A, API 192.168.1.38:8081.
- Frontend y backend .NET 7 compilados, con SQL del 03 al 05/12 y reversión modificada el 01/12. Ambos ZIP incluyen seis SQL idénticos a sus fuentes y sql/LEEME.md. No se verificó el estado de ejecución en destino ni se ejecutó SQL.
- Pasaron integridad ZIP, destinos, tokens, comprobación de ausencia de appsettings de API, verificación XML GRE y fecha de tickets. Sin pruebas contra sedes, proveedor DNI/RUC, correos o impresoras. Los ZIP contienen tokens en frontend y deben compartirse con personal autorizado. Conservar configuración, medios y llaves de cada servidor y respaldar antes de actualizar.
