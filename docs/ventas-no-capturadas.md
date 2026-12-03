# Reporte de ventas que no se capturaron

La pantalla consulta el reporte por concepto OBS y rango de fechas; permite buscar en todas las columnas mostradas y exportar los resultados filtrados a PDF. Al abrirla se selecciona y consulta **PUNTOS A ICA** por defecto. El selector omite **POR PASAR (REGISTRO)** y **LIQUIDACIÓN DE PAGO**, incluso cuando la API los devuelve; las demás opciones disponibles se mantienen.

La barra de filtros sitúa el buscador a la izquierda y el selector de concepto a su derecha, junto a las demás acciones y fechas. La búsqueda filtra inmediatamente los registros cargados, sin distinguir mayúsculas; al cambiar de concepto se limpia.

El pie del listado muestra el total filtrado en un cuadro compacto con el componente de totales compartido por los listados.

En el PDF, el conteo de ítems aparece a la izquierda y el total filtrado a la derecha, con una fuente más grande y en negrita.
