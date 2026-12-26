import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import ts from 'typescript';

// Al restaurar, la papelera avisa con "restaurado correctamente" y recarga la
// lista. La recarga borraba el mensaje (y la fila restaurada desaparece, con
// lo que el foco se quedaba en el body).
//
// No hay DOM en este repo: se comprueba sobre el fuente.

const source = readFileSync(new URL('../../src/pages/PapeleraPage.tsx', import.meta.url), 'utf8');
const sourceFile = ts.createSourceFile('PapeleraPage.tsx', source, ts.ScriptTarget.ES2020, true, ts.ScriptKind.TSX);

function componentStatements(): ts.NodeArray<ts.Statement> {
  const fn = sourceFile.statements.find(
    (stmt): stmt is ts.FunctionDeclaration => ts.isFunctionDeclaration(stmt) && stmt.name?.text === 'PapeleraPage'
  );
  assert.ok(fn?.body, 'No se encuentra el componente PapeleraPage.');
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

test('la recarga no borra el mensaje que le pasa la accion', () => {
  const load = findArrowFunction('load');
  assert.ok(load, 'load() debe seguir existiendo.');
  assert.equal(load.parameters.length, 1, 'load() debe recibir el mensaje que debe sobrevivir a la recarga.');

  const argumentos = callsIn(load, 'setMessage').map((llamada) => llamada.arguments[0]?.getText(sourceFile));
  assert.ok(argumentos.includes('mensaje'), 'load() debe pintar el mensaje recibido.');
  assert.equal(
    argumentos.includes('null'),
    false,
    'load() no puede limpiar el mensaje: la recarga borraria el aviso de exito.'
  );
});

test('restaurar pasa su mensaje de exito a la recarga', () => {
  const restore = findArrowFunction('restore');
  assert.ok(restore, 'restore() debe seguir existiendo.');

  const llamadas = callsIn(restore, 'load');
  assert.equal(llamadas.length, 1, 'restore() debe recargar una vez.');
  assert.equal(llamadas[0].arguments.length, 1, 'La recarga debe llevar el mensaje de exito.');
  assert.ok(
    llamadas[0].getText(sourceFile).includes('restaurado correctamente'),
    'El mensaje de exito debe viajar en la recarga, no escribirse antes y borrarse despues.'
  );
});

test('el mensaje de exito se anuncia como estado', () => {
  assert.match(
    source,
    /<p className="config-feedback" role="status">\{message\}<\/p>/,
    'El mensaje debe anunciarse con role="status".'
  );
});

test('al desaparecer la fila restaurada el foco va a un destino estable', () => {
  // Destino del foco: contenedor con tabIndex={-1} y sin outline.
  assert.match(
    source,
    /<div className="users-table-card" ref=\{destinoFocoRef\} tabIndex=\{-1\} style=\{\{ outline: 'none' \}\}>/,
    'Debe existir un destino de foco estable (contenedor con tabIndex={-1}) y sin outline.'
  );

  // Efecto que devuelve el foco cuando la fila ya no esta en la lista.
  const efectos = callsIn(sourceFile, 'useEffect');
  const efectoFoco = efectos.find((llamada) => llamada.getText(sourceFile).includes('destinoFocoRef'));
  assert.ok(efectoFoco, 'Debe existir un efecto que gestione el foco tras la recarga.');

  const texto = efectoFoco.getText(sourceFile);
  assert.ok(texto.includes('filaRestauradaRef.current'), 'El efecto debe mirar la fila que se acaba de restaurar.');
  assert.ok(texto.includes('rows.some'), 'Solo se mueve el foco si la fila ha desaparecido de la lista.');
  assert.ok(texto.includes('document.activeElement'), 'No se debe robar el foco si el usuario ya lo ha movido.');
  assert.ok(texto.includes('destinoFocoRef.current?.focus()'), 'El foco debe ir al destino estable.');

  const dependencias = efectoFoco.arguments[1];
  const deps = dependencias && ts.isArrayLiteralExpression(dependencias)
    ? dependencias.elements.map((elemento) => elemento.getText(sourceFile))
    : [];
  assert.ok(deps.includes('rows') && deps.includes('loading'), 'El efecto debe revisarse al cambiar filas y carga.');
});
