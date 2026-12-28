import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import ts from 'typescript';
import {
  avisoDivisasYaMostrado,
  buildAvisoDivisasSinTipoCambio,
  normalizarDivisasSinTipoCambio,
} from '../src/utils/dashboardDivisasSinTipoCambio.js';

// Lote 5 (B-1): una divisa sin tipo de cambio no aporta al total convertido.
// El frontend tiene que avisar de cuales se quedaron fuera, en espanol claro.

test('sin divisas sin tipo de cambio no hay aviso', () => {
  assert.equal(buildAvisoDivisasSinTipoCambio([]), null);
  assert.equal(buildAvisoDivisasSinTipoCambio(null), null);
  assert.equal(buildAvisoDivisasSinTipoCambio(undefined), null);
  assert.equal(buildAvisoDivisasSinTipoCambio(['  ']), null);
});

test('las divisas se normalizan, se quitan duplicados y se ordenan', () => {
  assert.deepEqual(normalizarDivisasSinTipoCambio(['usd', ' GBP ', 'USD', '']), ['GBP', 'USD']);
  assert.deepEqual(normalizarDivisasSinTipoCambio(undefined), []);
});

test('con una sola divisa el aviso habla de esa divisa', () => {
  const aviso = buildAvisoDivisasSinTipoCambio(['USD']);

  assert.ok(aviso);
  assert.equal(aviso.lead, 'El total no incluye USD.');
  assert.equal(aviso.detalle, 'No hay tipo de cambio para esa divisa.');
});

test('con varias divisas el aviso las enumera todas', () => {
  const aviso = buildAvisoDivisasSinTipoCambio(['USD', 'GBP']);

  assert.ok(aviso);
  assert.equal(aviso.lead, 'El total no incluye GBP y USD.');
  assert.equal(aviso.detalle, 'No hay tipo de cambio para esas divisas.');
});

test('el texto completo dice que el total no incluye esas divisas', () => {
  const aviso = buildAvisoDivisasSinTipoCambio(['USD', 'GBP']);

  assert.ok(aviso);
  assert.equal(`${aviso.lead} ${aviso.detalle}`, 'El total no incluye GBP y USD. No hay tipo de cambio para esas divisas.');
});

// /dashboard/evolucion tambien devuelve las divisas sin tipo de cambio: la
// tarjeta de evolucion debe avisar, pero sin repetir el aviso que la pagina
// ya pinta para esas mismas divisas.

test('el aviso se considera repetido solo si la pagina ya avisa de las mismas divisas', () => {
  assert.equal(avisoDivisasYaMostrado(['USD'], ['USD']), true);
  assert.equal(avisoDivisasYaMostrado(['usd', 'USD'], ['USD']), true);
  assert.equal(avisoDivisasYaMostrado(['USD', 'GBP'], ['USD']), false, 'La pagina no avisa de GBP: la tarjeta si debe avisar.');
  assert.equal(avisoDivisasYaMostrado(['USD'], ['USD', 'GBP']), false);
  assert.equal(avisoDivisasYaMostrado(['USD'], undefined), false, 'Si la pagina no avisa, la tarjeta es la unica que lo pinta.');
  assert.equal(avisoDivisasYaMostrado(undefined, ['USD']), false);
  assert.equal(avisoDivisasYaMostrado([], []), false, 'Sin divisas no hay nada que repetir.');
});

const fuenteTipos = readFileSync(new URL('../../src/types/index.ts', import.meta.url), 'utf8');
const archivoTipos = ts.createSourceFile('index.ts', fuenteTipos, ts.ScriptTarget.ES2020, true, ts.ScriptKind.TS);

test('el tipo de la evolucion declara divisas_sin_tipo_cambio como opcional', () => {
  const interfaz = archivoTipos.statements.find(
    (stmt): stmt is ts.InterfaceDeclaration => ts.isInterfaceDeclaration(stmt) && stmt.name.text === 'DashboardEvolucion'
  );
  assert.ok(interfaz, 'No se encuentra la interfaz DashboardEvolucion.');

  const propiedad = interfaz.members.find(
    (miembro): miembro is ts.PropertySignature =>
      ts.isPropertySignature(miembro) && ts.isIdentifier(miembro.name) && miembro.name.text === 'divisas_sin_tipo_cambio'
  );
  assert.ok(propiedad, 'DashboardEvolucion debe declarar divisas_sin_tipo_cambio.');
  assert.ok(propiedad.questionToken, 'La propiedad debe ser opcional: el backend puede no enviarla.');
  assert.equal(propiedad.type?.getText(archivoTipos), 'string[]');
});

const fuenteTarjeta = readFileSync(new URL('../../src/components/dashboard/EvolucionCard.tsx', import.meta.url), 'utf8');

test('la tarjeta de evolucion pinta el aviso de divisas sin tipo de cambio', () => {
  assert.ok(
    fuenteTarjeta.includes("from '@/components/dashboard/DivisasSinTipoCambioAviso'"),
    'EvolucionCard debe usar el aviso compartido.'
  );
  assert.match(
    fuenteTarjeta,
    /<DivisasSinTipoCambioAviso divisas=\{divisasSinTipoCambio\}/,
    'EvolucionCard debe pintar el aviso con las divisas de la evolucion.'
  );
  assert.ok(
    fuenteTarjeta.includes('avisoDivisasYaMostrado(divisasSinTipoCambio, divisasYaAvisadas)'),
    'EvolucionCard no debe repetir el aviso que la pagina ya pinta.'
  );
});

test('las paginas con tarjeta de evolucion le pasan las divisas del servidor', () => {
  const titulares = readFileSync(new URL('../../src/pages/TitularesPage.tsx', import.meta.url), 'utf8');
  const cuentas = readFileSync(new URL('../../src/pages/CuentasPage.tsx', import.meta.url), 'utf8');

  assert.ok(
    titulares.includes('divisasSinTipoCambio={evolucion.divisas_sin_tipo_cambio}'),
    'TitularesPage debe pasar las divisas sin tipo de cambio de la evolucion.'
  );
  assert.ok(
    cuentas.includes('divisasSinTipoCambio={evolucion.divisas_sin_tipo_cambio}'),
    'CuentasPage debe pasar las divisas sin tipo de cambio de la evolucion.'
  );
  assert.ok(
    cuentas.includes('divisasYaAvisadas={saldosDivisa?.divisas_sin_tipo_cambio}'),
    'CuentasPage ya pinta el aviso de los saldos por divisa: no debe repetirlo en la tarjeta.'
  );
});
