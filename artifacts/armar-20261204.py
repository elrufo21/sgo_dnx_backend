from pathlib import Path
import shutil, zipfile, hashlib
root = Path.cwd()
for site in ('ICA', 'COMAS'):
    dest = root / 'artifacts' / f'deploy-{site}-20261204-completo'
    prior = root / 'artifacts' / f'deploy-{site}-20261201-sesion' / 'sql' / '20261130-sesion'
    shutil.copytree(prior, dest / 'sql' / '20261130-sesion', dirs_exist_ok=True)
    target = dest / 'sql' / '20261203-04'
    target.mkdir(parents=True, exist_ok=True)
    for name in ('20261203_editar_productos_obs_indicador.sql','20261203_consulta_nota_credito_pdf.sql','20261204_nota_credito_detalle_web.sql'):
        shutil.copy2(root / 'scripts/sql' / name, target / name)
    (target / 'LEEME.md').write_text('''# SQL para revision del responsable\n\nNo se ha confirmado que estos scripts se hayan ejecutado en ninguna sede. Comparar el estado de cada base antes de aplicar cambios y respaldar los objetos y datos afectados.\n\n- `20261203_editar_productos_obs_indicador.sql`: crea el indicador desactivado por compania si falta; revisar validaciones y activar solo cuando corresponda.\n- `20261203_consulta_nota_credito_pdf.sql`: consulta de referencia de solo lectura, requiere completar los parametros; no instala objetos.\n- `20261204_nota_credito_detalle_web.sql`: crea o actualiza el procedimiento de detalle. La API conserva una consulta alternativa cuando no existe; respaldar su definicion antes de actualizar. Si falla ALTER despues de crear el procedimiento provisional, corregir antes de usarlo.\n\nSintaxis analizada para SQL Server 2008; no se ejecutaron en bases ni se verifico comportamiento. Los SQL de otras carpetas son historicos y se aplican solo si el responsable determina que faltan. La reversion nunca se ejecuta por rutina.\n''', encoding='utf-8')
    with (dest / 'README.md').open('a', encoding='utf-8') as f:
        f.write('\n## Actualizacion 2026-12-04\n\nRevisar `sql/20261203-04/LEEME.md` y dependencias historicas con el responsable SQL. Conservar appsettings, medios y llaves del servidor. Respaldar API y web. Actualizar la extension y el agente por estacion, conservando la configuracion del agente y comprobando que el token coincida con la web. Los paquetes contienen token y son confidenciales. No se han desplegado ni probado en las sedes.\n')
    output = root / 'artifacts' / f'deploy-{site}-20261204-back-front-sql.zip'
    with zipfile.ZipFile(output, 'w', zipfile.ZIP_DEFLATED, compresslevel=6) as z:
        for file in sorted(dest.rglob('*')):
            if file.is_file(): z.write(file, file.relative_to(dest).as_posix())
    with zipfile.ZipFile(output) as z:
        assert z.testzip() is None
        for file in dest.rglob('*'):
            if file.is_file(): assert hashlib.sha256(file.read_bytes()).digest() == hashlib.sha256(z.read(file.relative_to(dest).as_posix())).digest()
        print(site, len(z.namelist()), hashlib.sha256(output.read_bytes()).hexdigest().upper())
