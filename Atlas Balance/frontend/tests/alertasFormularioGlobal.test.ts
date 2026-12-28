import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import ts from 'typescript';

// Guardar o borrar una alerta por cuenta o por tipo recarga la lista, y esa
// recarga rehidrataba el formulario de "Alerta global": lo que el usuario
// habia escrito sin guardar se perdia. El formulario global solo debe
// rehidratarse en la carga inicial y tras guardar la propia alerta global.
//
// No hay DOM en este repo: se comprueba sobre el fuente.

const source = readFileSync(new URL('../../src/pages/AlertasPage.tsx', import.meta.url), 'utf8');
const sourceFile = ts.createSourceFile('AlertasPage.tsx', source, ts.ScriptTarget.ES2020, true, ts.ScriptKind.TSX);

function componentStatements(): ts.NodeArray<ts.Statement> {
  const fn = sourceFile.statements.find(
    (stmt): stmt is ts.FunctionDeclaration => ts.isFunctionDeclaration(stmt) && stmt.name?.text === 'AlertasPage'
  );
  assert.ok(fn?.body, 'No se encuentra el componente AlertasPage.');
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

function enclosingIfCondition(node: ts.Node): string | undefined {
  let actual: ts.Node | undefined = node.parent;
  while (actual) {
    if (ts.isIfStatement(actual)) {
      return actual.expression.getText(sourceFile);
    }
    actual = actual.parent;
  }
  return undefined;
}

test('la carga solo rehidrata el formulario global cuando se pide expresamente', () => {
  const load = findArrowFunction('loadConfiguracion');
  assert.ok(load, 'loadConfiguracion() debe seguir existiendo.');

  const llamadas = callsIn(load, 'hydrateForms');
  assert.ok(llamadas.length > 0, 'loadConfiguracion() debe poder rehidratar el formulario global.');

  for (const llamada of llamadas) {
    const condicion = enclosingIfCondition(llamada);
    assert.ok(condicion, 'hydrateForms() no puede ejecutarse siempre: borraria lo escrito sin guardar.');
    assert.ok(
      condicion.includes('rehidratarGlobal'),
      `hydrateForms() solo puede llamarse si se pide rehidratar: la guarda es "${condicion}".`
    );
  }
});

test('la carga inicial y el guardado de la alerta global si rehidratan', () => {
  assert.match(
    source,
    /void loadConfiguracion\(\{ rehidratarGlobal: true \}\)/,
    'La carga inicial debe pintar en el formulario la alerta global del servidor.'
  );

  const saveGlobal = findArrowFunction('saveGlobalAlert');
  assert.ok(saveGlobal, 'saveGlobalAlert() debe seguir existiendo.');
  const llamadas = callsIn(saveGlobal, 'loadConfiguracion');
  assert.ok(llamadas.length > 0, 'Guardar la alerta global debe recargar la configuracion.');
  assert.ok(
    llamadas.every((llamada) => llamada.getText(sourceFile).includes('rehidratarGlobal: true')),
    'Tras guardar la alerta global el formulario debe mostrar lo guardado.'
  );
});

test('guardar o borrar una alerta por cuenta o por tipo no pisa el formulario global', () => {
  for (const nombre of ['saveCuentaAlert', 'saveTipoAlert', 'deleteAlert']) {
    const fn = findArrowFunction(nombre);
    assert.ok(fn, `${nombre}() debe seguir existiendo.`);

    const llamadas = callsIn(fn, 'loadConfiguracion');
    assert.ok(llamadas.length > 0, `${nombre}() debe recargar la lista de alertas.`);
    for (const llamada of llamadas) {
      assert.equal(
        llamada.getText(sourceFile).includes('rehidratarGlobal'),
        false,
        `${nombre}() no puede rehidratar el formulario global: perderia lo escrito sin guardar.`
      );
    }
  }
});
