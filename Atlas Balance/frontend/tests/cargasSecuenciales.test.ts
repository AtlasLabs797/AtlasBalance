import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import ts from 'typescript';

// Una respuesta que llega fuera de orden (el usuario cambia de filtro, de
// pagina o de periodo mientras la peticion esta en vuelo) no debe escribir
// datos, ni error, ni apagar el estado de carga de la peticion vigente.
//
// La regla vive en `utils/peticionSecuencial.ts` (testeable sin DOM) y estas
// paginas la aplican igual que PapeleraPage.

interface Carga {
  pagina: string;
  ruta: string;
  componente: string;
  /** Funcion de carga (flecha) o, si no existe, el efecto que la contiene. */
  funcion?: string;
  /** Setters de datos: siempre dentro de una comprobacion de vigencia. */
  datos: string[];
  /** Setters de estado: solo se exigen las escrituras que no son el estado inicial. */
  estado: string[];
}

const CARGAS: Carga[] = [
  {
    pagina: 'TitularesPage',
    ruta: '../../src/pages/TitularesPage.tsx',
    componente: 'TitularesPage',
    funcion: 'loadTitulares',
    datos: ['setItems', 'setTotalPages'],
    estado: ['setError', 'setLoading'],
  },
  {
    pagina: 'CuentasPage',
    ruta: '../../src/pages/CuentasPage.tsx',
    componente: 'CuentasPage',
    funcion: 'loadData',
    datos: ['setItems', 'setTotalPages'],
    estado: ['setError', 'setLoading'],
  },
  {
    pagina: 'CuentasPage',
    ruta: '../../src/pages/CuentasPage.tsx',
    componente: 'CuentasPage',
    funcion: 'loadAuxData',
    datos: ['setTitulares', 'setDivisas', 'setFormatos', 'setForm'],
    estado: ['setAuxError'],
  },
  {
    pagina: 'FormatosImportacionPage',
    ruta: '../../src/pages/FormatosImportacionPage.tsx',
    componente: 'FormatosImportacionPage',
    funcion: 'loadData',
    datos: ['setItems', 'setTotalPages'],
    estado: ['setError', 'setLoading'],
  },
  {
    pagina: 'FormatosImportacionPage',
    ruta: '../../src/pages/FormatosImportacionPage.tsx',
    componente: 'FormatosImportacionPage',
    funcion: 'loadDivisas',
    datos: ['setDivisas', 'setForm'],
    estado: [],
  },
  {
    pagina: 'FormatosImportacionPage',
    ruta: '../../src/pages/FormatosImportacionPage.tsx',
    componente: 'FormatosImportacionPage',
    funcion: 'loadSuggestedTags',
    datos: ['setSuggestedTags'],
    estado: [],
  },
  {
    pagina: 'PaisesPage',
    ruta: '../../src/pages/configuracion/PaisesPage.tsx',
    componente: 'PaisesPage',
    funcion: 'loadPaises',
    datos: ['setItems', 'setTotalPages'],
    estado: ['setError', 'setLoading'],
  },
  {
    pagina: 'BackupsPage',
    ruta: '../../src/pages/BackupsPage.tsx',
    componente: 'BackupsPage',
    funcion: 'fetchRows',
    datos: ['setRows', 'setTotalPages'],
    estado: ['setError', 'setLoading'],
  },
  {
    pagina: 'BackupsPage',
    ruta: '../../src/pages/BackupsPage.tsx',
    componente: 'BackupsPage',
    funcion: 'fetchConfig',
    datos: ['setConfig', 'setDraft'],
    estado: ['setError', 'setConfigLoading'],
  },
  {
    pagina: 'BackupsPage',
    ruta: '../../src/pages/BackupsPage.tsx',
    componente: 'BackupsPage',
    funcion: 'fetchDriveFiles',
    datos: ['setDriveFiles'],
    estado: ['setError', 'setDriveFilesLoading'],
  },
  {
    pagina: 'TitularDetailPage',
    ruta: '../../src/pages/TitularDetailPage.tsx',
    componente: 'TitularDetailPage',
    datos: ['setData'],
    estado: ['setError', 'setLoading'],
  },
];

const fuentes = new Map<string, { source: string; sourceFile: ts.SourceFile }>();

function cargar(carga: Carga): { source: string; sourceFile: ts.SourceFile } {
  const cacheado = fuentes.get(carga.ruta);
  if (cacheado) {
    return cacheado;
  }
  const source = readFileSync(new URL(carga.ruta, import.meta.url), 'utf8');
  const sourceFile = ts.createSourceFile(carga.pagina, source, ts.ScriptTarget.ES2020, true, ts.ScriptKind.TSX);
  const entrada = { source, sourceFile };
  fuentes.set(carga.ruta, entrada);
  return entrada;
}

function visit(node: ts.Node, fn: (node: ts.Node) => void): void {
  fn(node);
  ts.forEachChild(node, (child) => visit(child, fn));
}

function componentStatements(sourceFile: ts.SourceFile, componente: string): ts.NodeArray<ts.Statement> {
  const fn = sourceFile.statements.find(
    (stmt): stmt is ts.FunctionDeclaration => ts.isFunctionDeclaration(stmt) && stmt.name?.text === componente
  );
  assert.ok(fn?.body, `No se encuentra el componente ${componente}.`);
  return fn.body.statements;
}

// Nodo con la carga: la flecha declarada con ese nombre (suelta o dentro de
// useCallback) o, si no hay funcion con nombre, el efecto que la contiene.
function nodoCarga(carga: Carga): ts.Node {
  const { sourceFile } = cargar(carga);
  if (!carga.funcion) {
    const efecto = componentStatements(sourceFile, carga.componente)
      .flatMap((stmt) => (ts.isExpressionStatement(stmt) ? [stmt.expression] : []))
      .find(
        (expr): expr is ts.CallExpression =>
          ts.isCallExpression(expr) && ts.isIdentifier(expr.expression) && expr.expression.text === 'useEffect'
      );
    assert.ok(efecto, `${carga.pagina}: no se encuentra el efecto que carga los datos.`);
    return efecto;
  }

  for (const stmt of componentStatements(sourceFile, carga.componente)) {
    if (!ts.isVariableStatement(stmt)) {
      continue;
    }
    for (const decl of stmt.declarationList.declarations) {
      if (!ts.isIdentifier(decl.name) || decl.name.text !== carga.funcion || !decl.initializer) {
        continue;
      }
      if (ts.isArrowFunction(decl.initializer)) {
        return decl.initializer;
      }
      if (ts.isCallExpression(decl.initializer)) {
        const primero = decl.initializer.arguments[0];
        if (primero && ts.isArrowFunction(primero)) {
          return primero;
        }
      }
    }
  }

  assert.fail(`${carga.pagina}: no se encuentra la carga ${carga.funcion}.`);
}

// Guarda que protege una escritura: la rama THEN de un if de vigencia, o una
// salida temprana previa en el mismo bloque (if (!vigente) return;). Los if que
// no son de vigencia (p. ej. "si es admin") no cuentan: se sigue subiendo.
function guardText(node: ts.Node, sourceFile: ts.SourceFile): string | undefined {
  let actual: ts.Node | undefined = node.parent;
  while (actual) {
    if (ts.isIfStatement(actual)) {
      const condicion = actual.expression.getText(sourceFile);
      if (condicion.includes('esActual')) {
        const ramaThen = actual.thenStatement;
        const dentroDeThen =
          node.getStart(sourceFile) >= ramaThen.getStart(sourceFile) && node.getEnd() <= ramaThen.getEnd();
        return dentroDeThen ? condicion : `ELSE(${condicion})`;
      }
    }
    actual = actual.parent;
  }

  // Se suben los bloques que contienen la escritura (p. ej. el else de "si es
  // admin"). Una guarda solo vale si no hay un await sin su propia guarda entre ella y la
  // escritura.
  let hijo: ts.Node = node;
  actual = node.parent;
  while (actual) {
    if (ts.isBlock(actual)) {
      const indice = actual.statements.findIndex((s) => s === hijo);
      for (let i = indice - 1; i >= 0; i -= 1) {
        const previo = actual.statements[i];
        if (esSalidaPorVigencia(previo, sourceFile)) {
          return previo.expression.getText(sourceFile);
        }
        if (contieneAwaitSinGuarda(previo, sourceFile)) {
          return undefined;
        }
      }
    }
    if (ts.isFunctionLike(actual)) {
      return undefined;
    }
    hijo = actual;
    actual = actual.parent;
  }

  return undefined;
}

function esSalidaPorVigencia(nodo: ts.Statement, sourceFile: ts.SourceFile): nodo is ts.IfStatement {
  if (!ts.isIfStatement(nodo) || !nodo.expression.getText(sourceFile).includes('esActual')) {
    return false;
  }
  const rama = nodo.thenStatement;
  return ts.isReturnStatement(rama) || (ts.isBlock(rama) && rama.statements.some((s) => ts.isReturnStatement(s)));
}

// true si dentro de `nodo` hay un await sin guarda de vigencia detras.
function contieneAwaitSinGuarda(nodo: ts.Node, sourceFile: ts.SourceFile): boolean {
  let sinGuarda = false;
  visit(nodo, (child) => {
    if (ts.isAwaitExpression(child)) {
      sinGuarda = true;
    } else if (ts.isIfStatement(child) && esSalidaPorVigencia(child, sourceFile)) {
      sinGuarda = false;
    }
  });
  return sinGuarda;
}

function callsIn(node: ts.Node, name: string): ts.CallExpression[] {
  const calls: ts.CallExpression[] = [];
  visit(node, (child) => {
    if (ts.isCallExpression(child) && ts.isIdentifier(child.expression) && child.expression.text === name) {
      calls.push(child);
    }
  });
  return calls;
}

test('cada pagina usa la secuencia de peticion compartida', () => {
  const vistas = new Set<string>();
  for (const carga of CARGAS) {
    if (vistas.has(carga.pagina)) {
      continue;
    }
    vistas.add(carga.pagina);
    const { source } = cargar(carga);
    assert.ok(
      source.includes("from '@/utils/peticionSecuencial'"),
      `${carga.pagina} debe importar la secuencia de peticion compartida.`
    );
    assert.ok(source.includes('crearSecuenciaPeticion()'), `${carga.pagina} debe crear su secuencia.`);
  }
});

test('cada carga abre una peticion con numero de secuencia', () => {
  for (const carga of CARGAS) {
    const nodo = nodoCarga(carga);
    assert.ok(
      nodo.getText(cargar(carga).sourceFile).includes('siguiente()'),
      `${carga.pagina}/${carga.funcion ?? 'efecto'}: la carga debe abrir una secuencia nueva.`
    );
  }
});

test('una respuesta obsoleta no escribe datos', () => {
  for (const carga of CARGAS) {
    const { sourceFile } = cargar(carga);
    const nodo = nodoCarga(carga);

    for (const nombre of carga.datos) {
      const llamadas = callsIn(nodo, nombre);
      assert.ok(llamadas.length > 0, `${carga.pagina}/${carga.funcion ?? 'efecto'}: debe escribir ${nombre}.`);
      for (const llamada of llamadas) {
        const guarda = guardText(llamada, sourceFile);
        assert.ok(guarda, `${carga.pagina}: ${nombre} debe escribirse dentro de una comprobacion de vigencia.`);
        assert.ok(guarda.includes('esActual'), `${carga.pagina}: ${nombre} solo puede escribirse si la respuesta es la vigente.`);
        assert.ok(!guarda.startsWith('ELSE('), `${carga.pagina}: ${nombre} no puede escribirse en la rama ELSE.`);
      }
    }
  }
});

test('una respuesta obsoleta no pinta error ni apaga la carga de la vigente', () => {
  for (const carga of CARGAS) {
    const { sourceFile } = cargar(carga);
    const nodo = nodoCarga(carga);

    for (const nombre of carga.estado) {
      const llamadas = callsIn(nodo, nombre);
      assert.ok(llamadas.length > 0, `${carga.pagina}/${carga.funcion ?? 'efecto'}: debe escribir ${nombre}.`);

      // El estado inicial (true / null) se escribe al abrir la peticion, no al
      // recibirla: no lleva guarda.
      const deRespuesta = llamadas.filter((llamada) => {
        const argumento = llamada.arguments[0]?.getText(sourceFile);
        return argumento !== 'true' && argumento !== 'null';
      });

      for (const llamada of deRespuesta) {
        const guarda = guardText(llamada, sourceFile);
        assert.ok(guarda, `${carga.pagina}: ${nombre} debe escribirse dentro de una comprobacion de vigencia.`);
        assert.ok(guarda.includes('esActual'), `${carga.pagina}: ${nombre} solo puede escribirse si la respuesta es la vigente.`);
        assert.ok(!guarda.startsWith('ELSE('), `${carga.pagina}: ${nombre} no puede escribirse en la rama ELSE.`);
      }
    }
  }
});
