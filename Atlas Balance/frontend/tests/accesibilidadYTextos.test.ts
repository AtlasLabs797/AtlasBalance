import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import ts from 'typescript';

// Lote de accesibilidad y textos (V-03.04).
//
// En este repo los tests unitarios no montan React: se comprueba el codigo
// fuente. Cada test falla si la correccion no esta hecha, asi que valida el
// comportamiento y no solo la presencia de una palabra.

const SRC = new URL('../../src/', import.meta.url);

function fuente(relativa: string): string {
  return readFileSync(new URL(relativa, SRC), 'utf8');
}

function crearSourceFile(relativa: string, contenido: string): ts.SourceFile {
  return ts.createSourceFile(relativa, contenido, ts.ScriptTarget.ES2020, true, ts.ScriptKind.TSX);
}

function nombreAtributo(prop: ts.JsxAttributeLike): string {
  return ts.isJsxAttribute(prop) && ts.isIdentifier(prop.name) ? prop.name.text : '';
}

type ElementoJsx = ts.JsxOpeningElement | ts.JsxSelfClosingElement;

/** Texto del atributo: el literal si es cadena, o la expresion si es `{...}`. */
function textoAtributo(nodo: ElementoJsx, nombre: string): string | undefined {
  const prop = nodo.attributes.properties.find((item) => nombreAtributo(item) === nombre);
  if (!prop || !ts.isJsxAttribute(prop)) {
    return undefined;
  }
  const init = prop.initializer;
  if (!init) {
    return '';
  }
  if (ts.isStringLiteral(init)) {
    return init.text;
  }
  if (ts.isJsxExpression(init) && init.expression) {
    return init.expression.getText();
  }
  return init.getText();
}

function tieneAtributo(nodo: ElementoJsx, nombre: string): boolean {
  return textoAtributo(nodo, nombre) !== undefined;
}

/** Elementos JSX que cumplen todos los filtros `[atributo, texto contenido]`. */
function elementos(sf: ts.SourceFile, filtros: Array<[string, string]>): ElementoJsx[] {
  const encontrados: ElementoJsx[] = [];
  const visit = (node: ts.Node) => {
    if (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) {
      const coincide = filtros.every(([nombre, texto]) => textoAtributo(node, nombre)?.includes(texto));
      if (coincide) {
        encontrados.push(node);
      }
    }
    ts.forEachChild(node, visit);
  };
  visit(sf);
  return encontrados;
}

/** Textos visibles de un archivo: literales de cadena y texto JSX (sin comentarios). */
function textosVisibles(relativa: string, contenido: string): string[] {
  const sf = crearSourceFile(relativa, contenido);
  const textos: string[] = [];
  const visit = (node: ts.Node) => {
    if (
      ts.isStringLiteral(node) ||
      ts.isNoSubstitutionTemplateLiteral(node) ||
      ts.isTemplateHead(node) ||
      ts.isTemplateMiddle(node) ||
      ts.isTemplateTail(node) ||
      ts.isJsxText(node)
    ) {
      const texto = node.text.replace(/\s+/g, ' ').trim();
      if (texto) {
        textos.push(texto);
      }
    }
    ts.forEachChild(node, visit);
  };
  visit(sf);
  return textos;
}

// ---------------------------------------------------------------- 1. estado

test('los selectores de modo exponen cual esta activo con aria-pressed', () => {
  const casos: Array<{ fichero: string; clics: string[] }> = [
    { fichero: 'pages/ExtractosPage.tsx', clics: ["setModo('revision')", "setModo('edicion')"] },
    { fichero: 'pages/PapeleraPage.tsx', clics: ['setTab(item.key)'] },
    { fichero: 'pages/AuditoriaPage.tsx', clics: ["setTab('sistema')", "setTab('integraciones')"] },
    { fichero: 'pages/RevisionPage.tsx', clics: ["setTab('comisiones')", "setTab('seguros')"] },
  ];

  for (const { fichero, clics } of casos) {
    const contenido = fuente(fichero);
    const sf = crearSourceFile(fichero, contenido);

    for (const clic of clics) {
      const botones = elementos(sf, [['onClick', clic]]);
      assert.equal(botones.length, 1, `${fichero}: no se encuentra el boton con onClick ${clic}.`);
      assert.ok(
        tieneAtributo(botones[0], 'aria-pressed'),
        `${fichero}: el boton con onClick ${clic} debe declarar aria-pressed.`
      );
    }

    // Sin role="tab" a medias: el contenedor es un grupo de botones.
    assert.equal(
      contenido.includes('role="tab"'),
      false,
      `${fichero} no debe usar role="tab" sin tabpanel ni flechas.`
    );
  }
});

test('las pestanas sin tablist viven en un grupo con nombre', () => {
  for (const fichero of ['pages/PapeleraPage.tsx', 'pages/AuditoriaPage.tsx', 'pages/RevisionPage.tsx']) {
    const sf = crearSourceFile(fichero, fuente(fichero));
    const grupo = elementos(sf, [['className', 'config-tabs']])[0];
    assert.ok(grupo, `${fichero}: no se encuentra el contenedor .config-tabs.`);
    assert.equal(textoAtributo(grupo, 'role'), 'group', `${fichero}: el contenedor debe ser role="group".`);
    assert.ok(
      (textoAtributo(grupo, 'aria-label') ?? '').length > 0,
      `${fichero}: el grupo debe tener aria-label.`
    );
  }
});

// ---------------------------------------------------------------- 2. paleta

test('la paleta atrapa y devuelve el foco con useDialogFocus', () => {
  const contenido = fuente('components/layout/CommandPalette.tsx');
  const sf = crearSourceFile('CommandPalette.tsx', contenido);

  assert.ok(
    contenido.includes("from '@/hooks/useDialogFocus'"),
    'La paleta debe usar el hook de foco de los dialogos.'
  );
  assert.ok(contenido.includes('useDialogFocus<HTMLDivElement>(open'), 'Debe abrir el dialogo con el hook.');
  assert.ok(
    contenido.includes('shouldRestoreFocus: () => !navegandoRef.current'),
    'No debe devolver el foco al disparador cuando se navega.'
  );
  assert.equal(
    contenido.includes("event.key === 'Escape'"),
    false,
    'El Escape lo gestiona useDialogFocus: no puede haber un segundo manejo.'
  );

  const dialogo = elementos(sf, [['role', 'dialog']])[0];
  assert.ok(dialogo, 'La paleta debe seguir siendo un dialogo.');
  assert.ok(tieneAtributo(dialogo, 'ref'), 'El panel debe recibir la ref del hook para la trampa de foco.');

  const hook = fuente('hooks/useDialogFocus.ts');
  assert.ok(hook.includes('shouldRestoreFocus'), 'El hook debe permitir no devolver el foco.');
});

test('la paleta sigue el patron combobox', () => {
  const sf = crearSourceFile('CommandPalette.tsx', fuente('components/layout/CommandPalette.tsx'));

  const input = elementos(sf, [['className', 'app-palette-input']])[0];
  assert.ok(input, 'No se encuentra el input de la paleta.');
  assert.equal(textoAtributo(input, 'role'), 'combobox');
  assert.ok(tieneAtributo(input, 'aria-expanded'), 'El input debe declarar aria-expanded.');
  assert.ok(tieneAtributo(input, 'aria-controls'), 'El input debe declarar aria-controls.');
  assert.ok(tieneAtributo(input, 'aria-activedescendant'), 'El input debe declarar aria-activedescendant.');

  const lista = elementos(sf, [['role', 'listbox']])[0];
  assert.ok(lista, 'No se encuentra el cuerpo de resultados.');
  assert.ok(tieneAtributo(lista, 'id'), 'La lista necesita id para aria-controls.');

  const opciones = elementos(sf, [['className', 'app-palette-item'], ['type', 'button']]);
  assert.equal(opciones.length, 2, 'Las dos listas de resultados deben pintar opciones.');
  for (const opcion of opciones) {
    assert.equal(textoAtributo(opcion, 'role'), 'option');
    assert.ok(tieneAtributo(opcion, 'id'), 'Cada opcion necesita id para aria-activedescendant.');
    assert.ok(tieneAtributo(opcion, 'aria-selected'), 'Cada opcion debe declarar aria-selected.');
    assert.equal(textoAtributo(opcion, 'tabIndex'), '-1', 'Las opciones no son paradas de Tab.');
  }
});

// ---------------------------------------------------------------- 3. chat IA

test('al cerrar el chat IA el foco vuelve al boton que lo abre', () => {
  const contenido = fuente('components/layout/TopBar.tsx');
  const sf = crearSourceFile('TopBar.tsx', contenido);

  const boton = elementos(sf, [['className', 'ai-floating-button'], ['type', 'button']])[0];
  assert.ok(boton, 'No se encuentra el boton flotante del chat.');
  assert.ok(tieneAtributo(boton, 'ref'), 'El boton debe guardar una ref para poder devolverle el foco.');
  assert.match(
    contenido,
    /chatButtonRef\.current\?\.focus\(\)/,
    'El cierre debe devolver el foco al boton (si sigue montado).'
  );
  assert.match(contenido, /onClose=\{closeChat\}/, 'El panel debe cerrarse con el manejador que devuelve el foco.');
});

// ---------------------------------------------------------------- 4. validacion

test('la validacion local de UsuarioModal marca el campo y le da el foco', () => {
  const contenido = fuente('components/usuarios/UsuarioModal.tsx');

  const invalidos = contenido.match(/aria-invalid=\{campoInvalido === '[a-z_]+' \? true : undefined\}/g) ?? [];
  assert.equal(invalidos.length, 3, 'Email, nombre y contrasena deben marcar aria-invalid.');

  const descritos = contenido.match(/aria-describedby=\{campoInvalido === '[a-z_]+' \? ERROR_USUARIO_ID : undefined\}/g) ?? [];
  assert.equal(descritos.length, 3, 'Los tres campos deben apuntar al id del mensaje.');

  assert.match(contenido, /id=\{ERROR_USUARIO_ID\}/, 'El mensaje de error necesita id.');

  for (const campo of ['nombreRef', 'emailRef', 'passwordRef']) {
    assert.match(contenido, new RegExp(`${campo}\\.current\\?\\.focus\\(\\)`), `El foco debe ir a ${campo}.`);
  }

  // El nombre se valida antes que el email: el foco va al primer campo vacio.
  assert.ok(
    contenido.indexOf("setCampoInvalido('nombre_completo')") < contenido.indexOf("setCampoInvalido('email')"),
    'El nombre debe marcarse antes que el email.'
  );
});

test('la validacion local de DesgloseModal marca el campo y le da el foco', () => {
  const contenido = fuente('components/extractos/DesgloseModal.tsx');

  assert.match(contenido, /id=\{ERROR_DESGLOSE_ID\}/, 'El mensaje de error necesita id.');
  assert.match(
    contenido,
    /aria-invalid=\{campoInvalido\?\.index === index && campoInvalido\.campo === 'tercero_nombre'/,
    'El nombre de la linea debe marcar aria-invalid.'
  );
  assert.match(
    contenido,
    /aria-describedby=\{campoInvalido\?\.index === index && campoInvalido\.campo === 'importe'/,
    'El importe de la linea debe apuntar al id del mensaje.'
  );
  assert.match(contenido, /fieldRefs\.current\.get\(fieldKey\(index, 'tercero_nombre'\)\)\?\.focus\(\)/);
  assert.match(contenido, /fieldRefs\.current\.get\(fieldKey\(index, 'importe'\)\)\?\.focus\(\)/);
});

// ---------------------------------------------------------------- 5. textos

test('los textos visibles sin tilde se han corregido', () => {
  const cambios: Array<{ fichero: string; antes: string; despues: string }> = [
    { fichero: 'components/usuarios/UsuarioModal.tsx', antes: 'Quita los mas restrictivos', despues: 'Quita los más restrictivos' },
    { fichero: 'components/usuarios/UsuarioModal.tsx', antes: 'o ampla los mas generales', despues: 'o amplía los más generales' },
    { fichero: 'components/usuarios/UsuarioModal.tsx', antes: 'el pais elegidos', despues: 'el país elegidos' },
    { fichero: 'components/usuarios/UsuarioModal.tsx', antes: 'Mantener pais y titular', despues: 'Mantener país y titular' },
    { fichero: 'components/usuarios/UsuarioModal.tsx', antes: 'Nombre Completo', despues: 'Nombre completo' },
    { fichero: 'components/usuarios/UsuarioModal.tsx', antes: 'Nuevo Usuario', despues: 'Nuevo usuario' },
    { fichero: 'components/usuarios/UsuarioModal.tsx', antes: 'Editar Usuario', despues: 'Editar usuario' },
    { fichero: 'components/ia/AiChatPanel.tsx', antes: 'Pregunta sobre saldos, proyectos o registros…', despues: 'Pregunta sobre saldos, movimientos o alertas…' },
    { fichero: 'components/ia/AiChatPanel.tsx', antes: 'Nueva conversacion', despues: 'Nueva conversación' },
    { fichero: 'components/extractos/ExtractoTable.tsx', antes: 'Completa una fecha valida', despues: 'Completa una fecha válida' },
    { fichero: 'components/extractos/ExtractoTable.tsx', antes: 'Esta columna no admite ordenacion global.', despues: 'Esta columna no admite ordenación global.' },
    { fichero: 'components/extractos/DesgloseModal.tsx', antes: 'La linea', despues: 'La línea' },
    { fichero: 'components/extractos/DesgloseModal.tsx', antes: 'Sin lineas de desglose.', despues: 'Sin líneas de desglose.' },
    { fichero: 'components/extractos/DesgloseModal.tsx', antes: 'Lineas del desglose', despues: 'Líneas del desglose' },
    { fichero: 'components/extractos/DesgloseModal.tsx', antes: 'Eliminar linea', despues: 'Eliminar línea' },
    { fichero: 'components/extractos/DesgloseModal.tsx', antes: 'Si cierras ahora, se perderan.', despues: 'Si cierras ahora, se perderán.' },
    { fichero: 'pages/RevisionPage.tsx', antes: 'No se pudo guardar el estado de devolucion.', despues: 'No se pudo guardar el estado de devolución.' },
    { fichero: 'pages/RevisionPage.tsx', antes: 'Restaurar comision', despues: 'Restaurar comisión' },
    { fichero: 'pages/RevisionPage.tsx', antes: 'No es comision', despues: 'No es comisión' },
    { fichero: 'pages/BackupsPage.tsx', antes: 'copias en esta pagina', despues: 'copias en esta página' },
    { fichero: 'pages/BackupsPage.tsx', antes: 'la vinculacion con Google Drive', despues: 'la vinculación con Google Drive' },
    { fichero: 'pages/BackupsPage.tsx', antes: 'Dia del mes', despues: 'Día del mes' },
    { fichero: 'pages/BackupsPage.tsx', antes: 'Se generara en la primera subida', despues: 'Se generará en la primera subida' },
    { fichero: 'pages/BackupsPage.tsx', antes: 'Esperando autorizacion de Google...', despues: 'Esperando autorización de Google...' },
    { fichero: 'pages/BackupsPage.tsx', antes: 'Generar nuevo codigo', despues: 'Generar nuevo código' },
    { fichero: 'pages/ExtractosPage.tsx', antes: 'Se recargo la version vigente.', despues: 'Se recargó la versión vigente.' },
  ];

  const blobs = new Map<string, string>();
  for (const { fichero, antes, despues } of cambios) {
    if (!blobs.has(fichero)) {
      blobs.set(fichero, textosVisibles(fichero, fuente(fichero)).join('\n'));
    }
    const blob = blobs.get(fichero) as string;
    assert.ok(!blob.includes(antes), `${fichero} sigue mostrando "${antes}" sin tilde.`);
    assert.ok(blob.includes(despues), `${fichero} deberia mostrar "${despues}".`);
  }
});

test('el sentido del orden se anuncia con un icono, no con texto', () => {
  const contenido = fuente('components/extractos/ExtractoTable.tsx');

  assert.ok(contenido.includes('aria-sort='), 'La cabecera debe seguir anunciando el sentido con aria-sort.');
  assert.equal(
    contenido.includes("<small>{sortDir === 'asc' ? 'asc' : 'desc'}</small>"),
    false,
    'El texto visible asc/desc debe desaparecer.'
  );
  assert.ok(contenido.includes('<ArrowUp aria-hidden="true"'), 'Falta el icono ascendente.');
  assert.ok(contenido.includes('<ArrowDown aria-hidden="true"'), 'Falta el icono descendente.');
});

// ---------------------------------------------------------------- 6. rejilla

test('el checkbox de seleccion entra en el tabIndex roving de la rejilla', () => {
  const contenido = fuente('components/extractos/ExtractoTable.tsx');
  const sf = crearSourceFile('ExtractoTable.tsx', contenido);

  const checkbox = elementos(sf, [['aria-label', 'Seleccionar movimiento ${row.fila_numero}']])[0];
  assert.ok(checkbox, 'No se encuentra el checkbox de seleccion de fila.');
  assert.ok(
    tieneAtributo(checkbox, 'tabIndex'),
    'El checkbox no puede ser una parada de Tab por fila: necesita tabIndex roving.'
  );

  const contenedor = checkbox.parent;
  assert.ok(contenedor && ts.isJsxElement(contenedor), 'El checkbox debe vivir en una celda de la rejilla.');
  const celda = (contenedor as ts.JsxElement).openingElement;
  assert.ok(tieneAtributo(celda, 'tabIndex'), 'La celda de seleccion debe entrar en el tabIndex roving.');
  assert.ok(tieneAtributo(celda, 'onKeyDown'), 'La celda debe responder a las flechas.');
  assert.ok(tieneAtributo(celda, 'ref'), 'La celda debe registrarse para poder recibir el foco.');

  assert.match(
    contenido,
    /handleGridCellKeyDown\(event, virtualRow\.index, SELECTION_COL_INDEX\)/,
    'Las flechas deben mover el foco tambien por la columna de seleccion.'
  );
});

// ---------------------------------------------------------------- 7. animacion

test('los graficos respetan prefers-reduced-motion', () => {
  const hook = fuente('hooks/usePrefersReducedMotion.ts');
  assert.ok(hook.includes('useSyncExternalStore'), 'El hook debe leer la media query con useSyncExternalStore.');
  assert.ok(hook.includes('(prefers-reduced-motion: reduce)'), 'El hook debe consultar la media query.');
  assert.ok(hook.includes('export function usePrefersReducedMotion'));

  for (const fichero of [
    'components/dashboard/TitularSaldoBarChart.tsx',
    'components/dashboard/ConcentracionDonutCharts.tsx',
    'components/dashboard/EvolucionChart.tsx',
  ]) {
    const contenido = fuente(fichero);
    assert.ok(contenido.includes("from '@/hooks/usePrefersReducedMotion'"), `${fichero} debe importar el hook.`);
    assert.ok(contenido.includes('usePrefersReducedMotion()'), `${fichero} debe leer la preferencia.`);
    assert.ok(
      contenido.includes('isAnimationActive={!reducedMotion}'),
      `${fichero} debe apagar la animacion cuando el usuario pide menos movimiento.`
    );
  }

  // Las series que ya venian sin animacion se respetan.
  const evolucion = fuente('components/dashboard/EvolucionChart.tsx');
  assert.equal((evolucion.match(/isAnimationActive=\{false\}/g) ?? []).length, 3);
});

// ---------------------------------------------------------------- 8. nombres

test('los conmutadores tienen nombre accesible estable con aria-pressed', () => {
  const topbar = fuente('components/layout/TopBar.tsx');
  assert.ok(topbar.includes('aria-label="Modo oscuro"'), 'El tema de la barra superior necesita nombre estable.');
  assert.ok(topbar.includes("aria-pressed={theme === 'dark'}"));

  const login = fuente('pages/LoginPage.tsx');
  assert.ok(login.includes('aria-label="Modo oscuro"'), 'El tema del login necesita nombre estable.');
  assert.ok(login.includes('aria-label="Mostrar contraseña"'), 'El boton de contrasena necesita nombre estable.');
  assert.ok(login.includes('aria-pressed={showPassword}'));
  assert.equal(
    login.includes("aria-label={showPassword ? 'Ocultar contraseña' : 'Mostrar contraseña'}"),
    false,
    'El nombre accesible no puede cambiar con el estado.'
  );
});
