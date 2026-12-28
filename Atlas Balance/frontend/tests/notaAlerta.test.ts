import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import ts from 'typescript';
import { borradorNotaAlertaVigente, crearBorradorNotaAlerta, notaAlertaCambiada } from '../src/utils/notaAlerta.js';

// F-6: salir de la nota de alerta lanzaba un PATCH aunque el texto no hubiera
// cambiado. El test comprueba la decision (logica pura) y que el componente la
// aplique de verdad en el onBlur del campo (no hay DOM en este repo).

const source = readFileSync(new URL('../../src/components/extractos/ExtractoTable.tsx', import.meta.url), 'utf8');
const sourceFile = ts.createSourceFile('ExtractoTable.tsx', source, ts.ScriptTarget.ES2020, true, ts.ScriptKind.TSX);

function calledIdentifiers(node: ts.Node): string[] {
  const calls: string[] = [];
  const visit = (child: ts.Node) => {
    if (ts.isCallExpression(child) && ts.isIdentifier(child.expression)) {
      calls.push(child.expression.text);
    }
    ts.forEachChild(child, visit);
  };
  visit(node);
  return calls;
}

function nombreAtributo(prop: ts.JsxAttributeLike): string {
  return ts.isJsxAttribute(prop) && ts.isIdentifier(prop.name) ? prop.name.text : '';
}

// onBlur del input de la nota de alerta (aria-label "Nota de alerta para fila ...").
function onBlurNotaAlerta(): ts.ArrowFunction | undefined {
  let found: ts.ArrowFunction | undefined;
  const visit = (node: ts.Node) => {
    if (found) {
      return;
    }
    if (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) {
      const esNota = node.attributes.properties.some(
        (prop) => nombreAtributo(prop) === 'aria-label' && prop.getText().includes('Nota de alerta')
      );
      if (esNota) {
        const blur = node.attributes.properties.find(
          (prop): prop is ts.JsxAttribute => ts.isJsxAttribute(prop) && nombreAtributo(prop) === 'onBlur'
        );
        const init = blur?.initializer;
        if (init && ts.isJsxExpression(init) && init.expression && ts.isArrowFunction(init.expression)) {
          found = init.expression;
        }
      }
    }
    ts.forEachChild(node, visit);
  };
  visit(sourceFile);
  return found;
}

function sentencias(cuerpo: ts.ConciseBody): ts.Statement[] {
  return ts.isBlock(cuerpo) ? [...cuerpo.statements] : [];
}

test('una nota igual a la conocida no es un cambio', () => {
  assert.equal(notaAlertaCambiada('hola', 'hola'), false);
  assert.equal(notaAlertaCambiada('', ''), false);
  assert.equal(notaAlertaCambiada(null, ''), false);
  assert.equal(notaAlertaCambiada(undefined, ''), false);
});

test('una nota distinta si es un cambio', () => {
  assert.equal(notaAlertaCambiada('hola', 'hola '), true);
  assert.equal(notaAlertaCambiada('', 'revisar'), true);
  assert.equal(notaAlertaCambiada('hola', ''), true);
  assert.equal(notaAlertaCambiada(null, 'revisar'), true);
});

test('el onBlur de la nota de alerta solo guarda si la nota ha cambiado', () => {
  const onBlur = onBlurNotaAlerta();
  assert.ok(onBlur, 'No se encuentra el onBlur del campo de nota de alerta.');

  const guardas = sentencias(onBlur.body).filter(ts.isIfStatement);
  assert.equal(guardas.length, 1, 'El onBlur debe decidir con una unica guarda.');

  const guarda = guardas[0];
  assert.ok(
    calledIdentifiers(guarda.expression).includes('notaAlertaCambiada'),
    'La guarda del onBlur debe comparar la nota actual con la nota conocida.'
  );
  assert.ok(
    calledIdentifiers(guarda.thenStatement).includes('onToggleFlag'),
    'El PATCH de la nota debe salir de la rama que comprueba el cambio.'
  );
  if (guarda.elseStatement) {
    assert.equal(
      calledIdentifiers(guarda.elseStatement).filter((nombre) => nombre === 'onToggleFlag').length,
      0,
      'No debe haber un PATCH de la nota fuera de la guarda.'
    );
  }
});

test('el PATCH de la nota guarda el texto del campo, no el de la fila', () => {
  const onBlur = onBlurNotaAlerta();
  assert.ok(onBlur, 'No se encuentra el onBlur del campo de nota de alerta.');
  const guarda = sentencias(onBlur.body).find(ts.isIfStatement);
  assert.ok(guarda, 'El onBlur debe tener la guarda del cambio.');

  const llamadas: ts.CallExpression[] = [];
  const visit = (child: ts.Node) => {
    if (ts.isCallExpression(child) && ts.isIdentifier(child.expression) && child.expression.text === 'onToggleFlag') {
      llamadas.push(child);
    }
    ts.forEachChild(child, visit);
  };
  visit(guarda.thenStatement);

  assert.equal(llamadas.length, 1, 'El onBlur debe hacer un unico PATCH de la nota.');
  const argumentos = llamadas[0].arguments.map((arg) => arg.getText());
  assert.ok(argumentos.includes('note'), 'El PATCH debe enviar la nota editada.');
  assert.ok(!argumentos.includes('row.flagged_nota'), 'El PATCH no debe enviar la nota antigua de la fila.');
});

// El borrador local de la nota solo puede existir mientras se edita: si se
// queda para siempre, pisa en silencio la nota que haya puesto otro usuario.

test('el borrador sigue vigente mientras el servidor no cambia la nota', () => {
  const borrador = crearBorradorNotaAlerta('revisar', 'revisar con el banco');

  assert.equal(borrador.valor, 'revisar con el banco');
  assert.equal(borrador.base, 'revisar');
  assert.equal(
    borradorNotaAlertaVigente(borrador, 'revisar'),
    true,
    'Si el guardado falla el servidor no cambia y lo escrito se conserva.'
  );
});

test('el borrador se descarta cuando el servidor cambia la nota', () => {
  const borrador = crearBorradorNotaAlerta('revisar', 'revisar con el banco');

  assert.equal(
    borradorNotaAlertaVigente(borrador, 'nota de otro usuario'),
    false,
    'Si otro usuario pisa la nota, el borrador no puede taparla.'
  );
  assert.equal(
    borradorNotaAlertaVigente(borrador, 'revisar con el banco'),
    false,
    'Tras guardar bien el servidor devuelve lo enviado y el borrador cae.'
  );
});

test('una nota vacia en el servidor cuenta como cadena vacia', () => {
  const borrador = crearBorradorNotaAlerta(null, 'revisar');

  assert.equal(borrador.base, '');
  assert.equal(borradorNotaAlertaVigente(borrador, null), true);
  assert.equal(borradorNotaAlertaVigente(borrador, ''), true);
  assert.equal(borradorNotaAlertaVigente(borrador, 'revisar'), false);
});

test('la base del borrador no se reescribe mientras se sigue editando', () => {
  const borrador = crearBorradorNotaAlerta('revisar con el banco', 'revisar con el banco y el cliente', 'revisar');

  assert.equal(borrador.base, 'revisar', 'La base es la nota que habia al empezar a editar.');
});

// Efecto del componente que poda los borradores con el helper.
function efectoQueUsa(nombre: string): ts.CallExpression | undefined {
  let encontrado: ts.CallExpression | undefined;
  const visit = (node: ts.Node) => {
    if (!encontrado && ts.isCallExpression(node) && ts.isIdentifier(node.expression) && node.expression.text === 'useEffect') {
      if (node.getText().includes(nombre)) {
        encontrado = node;
      }
    }
    ts.forEachChild(node, visit);
  };
  visit(sourceFile);
  return encontrado;
}

test('el campo de la nota muestra el borrador mientras existe y la del servidor si no', () => {
  assert.match(
    source,
    /flagNotes\[row\.id\]\?\.valor \?\? row\.flagged_nota \?\? ''/,
    'El campo debe pintar el borrador solo mientras exista.'
  );
});

test('el borrador se crea al escribir, con la nota del servidor como base', () => {
  assert.match(
    source,
    /crearBorradorNotaAlerta\(row\.flagged_nota, next, prev\[row\.id\]\?\.base\)/,
    'El borrador debe recordar la nota del servidor que habia al empezar a editar.'
  );
});

test('el componente descarta el borrador cuando el servidor cambia la nota', () => {
  const efecto = efectoQueUsa('borradorNotaAlertaVigente');
  assert.ok(efecto, 'ExtractoTable debe podar los borradores con el helper.');

  const texto = efecto.getText();
  assert.ok(texto.includes('setFlagNotes'), 'El efecto debe actualizar los borradores.');
  assert.ok(texto.includes('delete next[rowId]'), 'El borrador caducado debe borrarse, no quedarse.');
  const dependencias = efecto.arguments[1];
  assert.ok(
    dependencias && ts.isArrayLiteralExpression(dependencias) && dependencias.elements.some((e) => e.getText() === 'rows'),
    'El efecto debe revisarse cuando cambian las filas del servidor.'
  );
});

test('al quitar la alerta se descarta el borrador local', () => {
  assert.ok(source.includes('onNoteDiscard()'), 'Al desmarcar la alerta el borrador debe descartarse.');
  assert.equal(
    source.includes("onNoteChange('')"),
    false,
    'Desmarcar la alerta no puede dejar un borrador vacio que pise la nota del servidor.'
  );
});
