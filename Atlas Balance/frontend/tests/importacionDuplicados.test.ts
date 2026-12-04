import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { createContext, runInContext } from 'node:vm';
import ts from 'typescript';

// H4 (Fase 3 del plan de duplicados): las filas que ya estan en la cuenta se
// marcan con la etiqueta "Ya importada" y se apagan con la clase "duplicada".
//
// Este repo no tiene DOM: los tests de frontend/tests/ trabajan sobre el
// fuente. Aqui se da un paso mas que en los demas: el helper que decide la
// clase y la etiqueta se EJECUTA de verdad. Se extrae del .tsx, se transpila
// con la API de TypeScript y se evalua en un contexto de vm, sin DOM ni React.

const pagePath = new URL('../../src/pages/ImportacionPage.tsx', import.meta.url);
const source = readFileSync(pagePath, 'utf8');

// Los helpers se extrajeron de la pagina a src/utils/importacion.ts: se siguen
// EJECUTANDO de verdad, solo cambia el fichero del que se leen.
const helpersPath = new URL('../../src/utils/importacion.ts', import.meta.url);
const helpersSource = readFileSync(helpersPath, 'utf8');
const helpersSourceFile = ts.createSourceFile('importacion.ts', helpersSource, ts.ScriptTarget.ES2020, true, ts.ScriptKind.TS);

const cssPath = new URL('../../src/styles/layout/importacion.css', import.meta.url);
const css = readFileSync(cssPath, 'utf8');

function findFunction(name: string): ts.FunctionDeclaration {
  const fn = helpersSourceFile.statements.find(
    (stmt): stmt is ts.FunctionDeclaration => ts.isFunctionDeclaration(stmt) && stmt.name?.text === name,
  );
  assert.ok(fn, `No se encuentra el helper ${name} en src/utils/importacion.ts.`);
  return fn;
}

function findConst(name: string): ts.VariableDeclaration {
  for (const stmt of helpersSourceFile.statements) {
    if (!ts.isVariableStatement(stmt)) {
      continue;
    }
    for (const decl of stmt.declarationList.declarations) {
      if (ts.isIdentifier(decl.name) && decl.name.text === name) {
        return decl;
      }
    }
  }
  throw new Error(`No se encuentra la constante ${name} en src/utils/importacion.ts.`);
}

interface ValidationRow {
  indice: number;
  valida: boolean;
  advertencias: string[];
}

interface Helpers {
  getValidationStatusLabel: (row: ValidationRow, indicesDuplicados?: number[]) => string;
  getValidationRowClassName: (row: ValidationRow, indicesDuplicados?: number[]) => string;
  contarFilasAImportar: (selectedRows: number[], indicesDuplicados?: number[]) => number;
}

function loadHelpers(): Helpers {
  // Los helpers se exportan desde el util: se quita el `export` para poder
  // evaluarlos como script suelto dentro del contexto de vm.
  const sinExport = (nodo: ts.Node) => nodo.getText(helpersSourceFile).replace(/^export\s+/, '');
  const snippet = [
    sinExport(findConst('ETIQUETA_YA_IMPORTADA')),
    sinExport(findFunction('getValidationStatusLabel')),
    sinExport(findFunction('getValidationRowClassName')),
    sinExport(findFunction('contarFilasAImportar')),
    'globalThis.__helpers = { getValidationStatusLabel, getValidationRowClassName, contarFilasAImportar };',
  ].join('\n');

  const js = ts.transpileModule(snippet, {
    compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
  }).outputText;

  const context: Record<string, unknown> = {};
  createContext(context);
  runInContext(js, context);
  return context.__helpers as Helpers;
}

const helpers = loadHelpers();

const filaValida: ValidationRow = { indice: 2, valida: true, advertencias: [] };
const filaInvalida: ValidationRow = { indice: 3, valida: false, advertencias: [] };
const filaConAviso: ValidationRow = { indice: 4, valida: true, advertencias: ['Ojo con el saldo'] };

test('la fila duplicada se etiqueta como "Ya importada"', () => {
  assert.equal(helpers.getValidationStatusLabel(filaValida, [2]), 'Ya importada');
  assert.equal(helpers.getValidationStatusLabel(filaConAviso, [4]), 'Ya importada');
});

test('una fila que no esta duplicada conserva su estado anterior', () => {
  assert.equal(helpers.getValidationStatusLabel(filaValida, [7]), 'Válida');
  assert.equal(helpers.getValidationStatusLabel(filaValida, []), 'Válida');
  assert.equal(helpers.getValidationStatusLabel(filaConAviso, []), 'Aviso importable');
  assert.equal(helpers.getValidationStatusLabel(filaInvalida, [3]), 'Error bloqueante');
});

test('la fila duplicada se apaga con la clase "duplicada"', () => {
  assert.equal(helpers.getValidationRowClassName(filaValida, [2]), 'duplicada');
  assert.equal(helpers.getValidationRowClassName(filaValida, []), '');
  assert.equal(helpers.getValidationRowClassName(filaConAviso, []), 'warning');
  assert.equal(helpers.getValidationRowClassName(filaInvalida, []), 'invalid');
  assert.equal(helpers.getValidationRowClassName(filaInvalida, [3]), 'invalid');
});

test('la tabla pinta la clase y el estado con los indices duplicados', () => {
  assert.ok(
    source.includes('getValidationRowClassName(row, indicesDuplicados)'),
    'La fila de la tabla debe usar getValidationRowClassName con los indices duplicados.',
  );
  assert.ok(
    source.includes('getValidationStatusLabel(row, indicesDuplicados)'),
    'La columna Estado debe usar getValidationStatusLabel con los indices duplicados.',
  );
  assert.ok(
    source.includes('<span className="pill">{estado}</span>'),
    'La etiqueta "Ya importada" debe pintarse con la clase pill del design system.',
  );
  assert.ok(
    source.includes('validacion?.indices_duplicados ?? []'),
    'La pagina debe leer los indices duplicados de la validacion.',
  );
});

test('la clase "duplicada" se define con variables del design system', () => {
  const regla = css.match(/\.import-validation-table tr\.duplicada td\s*\{[^}]*\}/);
  assert.ok(regla, 'Falta la regla .import-validation-table tr.duplicada td en importacion.css.');
  assert.ok(regla[0].includes('var(--surface-muted)'), 'La fila duplicada debe usar --surface-muted.');
  assert.ok(regla[0].includes('var(--text-secondary)'), 'La fila duplicada debe usar --text-secondary.');
});

test('el contador de seleccionadas no incluye las filas ya importadas', () => {
  assert.equal(helpers.contarFilasAImportar([1, 2, 3], [2]), 2);
  assert.equal(helpers.contarFilasAImportar([2], [2]), 0);
  assert.equal(helpers.contarFilasAImportar([1, 2, 3], []), 3);
  assert.equal(helpers.contarFilasAImportar([1, 2, 3]), 3);
});
