import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import ts from 'typescript';

// Verificar una devolucion avisa cuando no hay bonificacion candidata (o cuando
// la peticion falla) y despues recarga la lista. La recarga limpiaba el error y
// el aviso desaparecia antes de que el usuario pudiera leerlo.
//
// No hay DOM en este repo: se comprueba sobre el fuente.

const source = readFileSync(new URL('../../src/pages/RevisionPage.tsx', import.meta.url), 'utf8');
const sourceFile = ts.createSourceFile('RevisionPage.tsx', source, ts.ScriptTarget.ES2020, true, ts.ScriptKind.TSX);

function componentStatements(): ts.NodeArray<ts.Statement> {
  const fn = sourceFile.statements.find(
    (stmt): stmt is ts.FunctionDeclaration => ts.isFunctionDeclaration(stmt) && stmt.name?.text === 'RevisionPage'
  );
  assert.ok(fn?.body, 'No se encuentra el componente RevisionPage.');
  return fn.body.statements;
}

function findArrowFunction(name: string): ts.ArrowFunction | undefined {
  for (const stmt of componentStatements()) {
    if (!ts.isVariableStatement(stmt)) {
      continue;
    }
    for (const decl of stmt.declarationList.declarations) {
      if (ts.isIdentifier(decl.name) && decl.name.text === name && decl.initializer && ts.isArrowFunction(decl.initializer)) {
        return decl.initializer;
      }
    }
  }
  return undefined;
}

function callsIn(node: ts.Node, name: string): ts.CallExpression[] {
  const calls: ts.CallExpression[] = [];
  const visit = (child: ts.Node) => {
    if (ts.isCallExpression(child) && ts.isIdentifier(child.expression) && child.expression.text === name) {
      calls.push(child);
    }
    ts.forEachChild(child, visit);
  };
  visit(node);
  return calls;
}

function bloqueDe(fn: ts.ArrowFunction): ts.Block {
  assert.ok(ts.isBlock(fn.body), 'La funcion debe tener cuerpo de bloque.');
  return fn.body;
}

test('la recarga no borra el aviso que le pasa la accion', () => {
  const load = findArrowFunction('load');
  assert.ok(load, 'load() debe seguir existiendo.');
  assert.equal(load.parameters.length, 1, 'load() debe recibir el aviso que debe sobrevivir a la recarga.');

  const setErrorCalls = callsIn(load, 'setError');
  assert.ok(setErrorCalls.length > 0, 'load() debe escribir el error.');

  const argumentos = setErrorCalls.map((llamada) => llamada.arguments[0]?.getText(sourceFile));
  assert.ok(
    argumentos.includes('aviso'),
    'load() debe pintar el aviso recibido en vez de limpiar el error con null.'
  );
  assert.equal(
    argumentos.includes('null'),
    false,
    'load() no puede limpiar el error: la recarga borraria el aviso de la accion.'
  );
});

test('un fallo de la propia recarga no queda tapado por el aviso', () => {
  const load = findArrowFunction('load');
  assert.ok(load, 'load() debe seguir existiendo.');

  const catchClause = bloqueDe(load).statements.find(ts.isTryStatement)?.catchClause;
  assert.ok(catchClause, 'load() debe capturar el fallo de la peticion.');

  const setErrorEnCatch = callsIn(catchClause, 'setError');
  assert.ok(setErrorEnCatch.length > 0, 'Si la recarga falla debe pintarse su error.');
  assert.ok(
    setErrorEnCatch.some((llamada) => llamada.getText(sourceFile).includes('extractErrorMessage')),
    'El error de la recarga debe sustituir al aviso, no quedarse tapado por el.'
  );
});

test('verificar la devolucion pasa su aviso a la recarga', () => {
  const verificar = findArrowFunction('verificarDevolucion');
  assert.ok(verificar, 'verificarDevolucion() debe seguir existiendo.');

  const llamadas = callsIn(verificar, 'load');
  assert.ok(llamadas.length >= 2, 'La verificacion debe recargar tanto si no hay candidata como si falla.');

  for (const llamada of llamadas) {
    assert.equal(
      llamada.arguments.length,
      1,
      'Cada recarga debe llevar el aviso: load() sin argumento lo borraria.'
    );
  }

  const textos = llamadas.map((llamada) => llamada.getText(sourceFile));
  assert.ok(
    textos.some((texto) => texto.includes('data?.message')),
    'Sin bonificacion candidata debe mostrarse el mensaje del servidor.'
  );
  assert.ok(
    textos.some((texto) => texto.includes('extractErrorMessage')),
    'Si la verificacion falla debe mostrarse el error de la peticion.'
  );
});
