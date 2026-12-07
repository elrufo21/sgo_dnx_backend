# Captura SGO en Chrome Web Store

## Instalar y usar

Genera el ZIP con `powershell.exe -NoProfile -File .\scripts\build-chrome-store.ps1`. La carpeta con el mismo nombre sirve para una prueba con **Cargar descomprimida**. Usa solo una versiÃ³n de producciÃ³n a la vez y recarga la pestaÃ±a de OBS al cambiar la extensiÃ³n.

1. Abre **Captura SGO** desde la barra de Chrome. En la computadora de desarrollo ingresa `http://localhost:5173` o `http://127.0.0.1:5173`. Para un servidor remoto ingresa la direcciÃ³n HTTPS que proporciona soporte, por ejemplo `https://sgo.tuempresa.pe`, con puerto si corresponde.
2. Revisa los datos que se transfieren, marca la autorizaciÃ³n y elige **Guardar servidor**. Acepta el permiso de Chrome para ese host.
3. En OBS, abre una venta o resumen y pulsa el botÃ³n de envÃ­o. El formulario se abre en una pestaÃ±a nueva. SGO registra la venta cuando el usuario la confirma.
4. Cambia la direcciÃ³n desde el mismo icono al cambiar de sede. **Quitar servidor** elimina la configuraciÃ³n y retira el permiso.

Para Comas e ICA recomendamos un nombre HTTPS por sede. La extensiÃ³n sigue necesitando que el equipo alcance dicho servidor, normalmente mediante la red interna o VPN. El ZIP de tienda admite HTTPS con un certificado de confianza de Chrome. Los equipos que todavÃ­a usan el SGO por HTTP pueden seguir usando la instalaciÃ³n interna de la carpeta raÃ­z hasta contar con HTTPS.

## Texto de la ficha

**Nombre:** Captura SGO

**DescripciÃ³n corta:** Traslada ventas y resÃºmenes de OBS a los formularios del SGO de tu sede.

**DescripciÃ³n detallada:** Captura SGO agiliza el registro de ventas y resÃºmenes OBS/IOC en el SGO de tu organizaciÃ³n. Configura la direcciÃ³n de SGO en tu equipo o el servidor HTTPS de tu sede y pulsa el botÃ³n de envÃ­o en el comprobante o reporte abierto en OBS. La extensiÃ³n abre el formulario correspondiente para que revises los datos antes de registrarlos. Requiere acceso al portal OBS y a una instalaciÃ³n compatible de SGO.

**PropÃ³sito Ãºnico:** Trasladar los datos de una venta o un resumen que el usuario elige en OBS al formulario correspondiente del SGO configurado.

| Acceso | JustificaciÃ³n |
| --- | --- |
| Portal OBS | Mostrar los botones de envÃ­o y leer la venta o el reporte cuando la persona pulsa uno de esos botones. |
| Acceso opcional a HTTPS y localhost | La direcciÃ³n depende del entorno y se conoce al configurarla. Chrome solicita acceso al host que el usuario ingresa. La entrega comprueba el origen, el puerto, la ruta y la pestaÃ±a de la captura. HTTP se admite en localhost y 127.0.0.1. |
| `scripting` | Registrar el receptor de la captura para los formularios del SGO autorizado. |
| `storage` | Conservar la direcciÃ³n elegida y mantener temporalmente la captura en memoria de sesiÃ³n. |
| `alarms` | Eliminar capturas pendientes que no se reciben a tiempo. |

El paquete incluye el cÃ³digo de la extensiÃ³n. El servidor SGO es el destino de los datos. La extensiÃ³n no descarga cÃ³digo ejecutable.

## Privacidad y revisiÃ³n

Usa la [guÃ­a oficial de privacidad](https://developer.chrome.com/docs/webstore/cws-dashboard-privacy) para completar los campos con las prÃ¡cticas del responsable de SGO. El contenido que trata la extensiÃ³n puede incluir nombre, cÃ³digo y correo del miembro, datos fiscales visibles, fecha, nÃºmero de transacciÃ³n, cÃ³digos de producto, cantidades, descuento y totales. Se envÃ­a por el botÃ³n que pulsa el usuario y se entrega al SGO que autorizÃ³. El permiso de sitio se solicita al configurar ese destino. Los datos de la captura permanecen en memoria de sesiÃ³n hasta la entrega o caducidad a los dos minutos. Publica, en un sitio de la organizaciÃ³n accesible a los revisores, la polÃ­tica aprobada con el responsable, contacto y conservaciÃ³n aplicable a los registros de SGO. La configuraciÃ³n de la extensiÃ³n incluye el aviso y la autorizaciÃ³n antes del primer envÃ­o.

En el [panel de desarrolladores](https://chrome.google.com/webstore/devconsole/) carga el ZIP y configura la ficha en espaÃ±ol, la privacidad y la distribuciÃ³n. Para uso de personal de Comas e ICA, elige **Privada** si tu cuenta administrada lo permite. **No listada** permite instalar con el enlace y sirve si necesitas compartirla con cuentas externas. Ambas se gestionan desde [DistribuciÃ³n](https://developer.chrome.com/docs/webstore/cws-dashboard-distribution). Adjunta el [icono de 128 Ã— 128](../store/icons/icon-128.png) y la [captura de configuraciÃ³n de demostraciÃ³n](../../output/chrome-web-store/Captura-SGO-configuracion.jpg). Prepara una instancia HTTPS y cuentas de prueba con acceso a los dos formularios para los revisores. En el panel proporciona los pasos para enviar un comprobante y un resumen ficticios, siguiendo la [guÃ­a de publicaciÃ³n](https://developer.chrome.com/docs/webstore/publish).

### Borrador de polÃ­tica para validar con el responsable

**Responsable y contacto.** [RazÃ³n social responsable de SGO] administra Captura SGO. Las consultas y solicitudes sobre los datos se atienden en [correo de privacidad].

**Finalidad y datos.** Cuando una persona autorizada pulsa Enviar en OBS, Captura SGO traslada al formulario del SGO configurado los datos visibles de la venta o del resumen. Estos pueden incluir nombre, cÃ³digo y correo del miembro, datos fiscales, fecha, nÃºmero de transacciÃ³n, productos, cantidades e importes. La finalidad es preparar el registro de ventas y resÃºmenes para que el usuario los revise en SGO.

**Destino y conservaciÃ³n.** La extensiÃ³n entrega los datos al servidor autorizado por el usuario, mediante HTTP cuando estÃ¡ en el mismo equipo o HTTPS para otros servidores. La captura pendiente se mantiene en memoria de sesiÃ³n durante la entrega, hasta dos minutos. El navegador conserva la direcciÃ³n del servidor hasta que la persona la cambia o la quita. Cuando el usuario registra una venta o un resumen, el SGO conserva el registro durante [plazo y criterio de la organizaciÃ³n]. [Indicar los destinatarios o encargados que correspondan al SGO.]

**Control del usuario.** El usuario puede retirar la autorizaciÃ³n mediante **Quitar servidor** o en los permisos de sitio de Chrome. Las solicitudes sobre los registros guardados en SGO se tramitan por el contacto indicado. Las prÃ¡cticas de tratamiento de Captura SGO se ajustan a las restricciones de uso limitado de Chrome Web Store aplicables.

