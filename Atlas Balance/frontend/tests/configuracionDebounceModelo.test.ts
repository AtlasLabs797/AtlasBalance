import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

// V-03.04: el modelo y el nivel de pensamiento salen de Configuracion (ya no
// hay campo "Modelo" ni boton Guardar en la tarjeta) y se eligen en la caja del
// chat. El endpoint GET /ia/modelos sigue sin existir: el catalogo llega en
// /ia/conexiones y /ia/config.
//
// No hay DOM en este repo: el test comprueba sobre el fuente.

const pagina = readFileSync(new URL('../../src/pages/ConfiguracionPage.tsx', import.meta.url), 'utf8');
const tarjeta = readFileSync(new URL('../../src/components/ia/IaConexionCard.tsx', import.meta.url), 'utf8');
const panel = readFileSync(new URL('../../src/components/ia/IaConexionesPanel.tsx', import.meta.url), 'utf8');

test('ConfiguracionPage ya no pide /ia/modelos', () => {
  assert.equal(
    pagina.includes('/ia/modelos'),
    false,
    'El endpoint /ia/modelos se ha eliminado: ConfiguracionPage no debe volver a pedirlo.'
  );
});

test('ConfiguracionPage ya no usa el debounce de busqueda de modelos', () => {
  assert.equal(
    pagina.includes('useDebouncedValue'),
    false,
    'La busqueda de modelos ya no sale al servidor: no necesita debounce en ConfiguracionPage.'
  );
});

test('la tarjeta de conexion ya no tiene selector de modelo, nivel ni Guardar', () => {
  assert.equal(
    tarjeta.includes('Nivel de pensamiento'),
    false,
    'El nivel de pensamiento se elige en la caja del chat, no en la conexion.'
  );
  assert.equal(tarjeta.includes('Guardar'), false, 'La tarjeta ya no guarda modelo ni nivel.');
  assert.equal(tarjeta.includes('Personal'), false, 'Ya no hay conexiones personales.');
});

test('la tarjeta filtra el catalogo recibido con filtrarModelos', () => {
  assert.ok(
    tarjeta.includes("from '@/utils/aiModels'"),
    'IaConexionCard debe usar los helpers puros de aiModels.'
  );
  assert.ok(
    tarjeta.includes('filtrarModelos(modelos, busqueda)'),
    'La lista de modelos debe filtrar el catalogo recibido con el texto escrito.'
  );
});

test('el panel ya no guarda modelo ni nivel por conexion', () => {
  assert.equal(
    panel.includes('api.put'),
    false,
    'PUT /ia/conexiones/{id} desaparece: activar una conexion ya no exige modelo.'
  );
});
