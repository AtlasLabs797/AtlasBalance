import assert from 'node:assert/strict';
import test from 'node:test';
import {
  etiquetaCortaNivelPensamiento,
  etiquetaModelo,
  filtrarModelos,
  nivelesAdmitidos,
  normalizeThinkingMode,
  resolveActiveModel,
} from '../src/utils/aiModels.js';
import type { IaConfigModelo } from '../src/types/index.js';

// V-03.04: el modelo y el esfuerzo se eligen en la caja del chat entre los
// modelos que publica /ia/config. Aqui se prueba la logica pura.

const modelo = (over: Partial<IaConfigModelo> = {}): IaConfigModelo => ({
  id: 'openai/gpt-5',
  nombre: 'GPT-5',
  niveles_pensamiento: ['minimal', 'low', 'medium', 'high'],
  nivel_predeterminado: 'medium',
  gratuito: false,
  ...over,
});

void test('resolveActiveModel usa el modelo elegido si sigue en la lista', () => {
  const modelos = [modelo(), modelo({ id: 'qwen/qwen3-coder:free', nombre: 'Qwen3 Coder' })];
  assert.equal(resolveActiveModel('qwen/qwen3-coder:free', 'openai/gpt-5', modelos), 'qwen/qwen3-coder:free');
  assert.equal(resolveActiveModel('  openai/gpt-5  ', '', modelos), 'openai/gpt-5');
});

void test('resolveActiveModel cae al modelo de la configuracion si el elegido ya no esta', () => {
  const modelos = [modelo(), modelo({ id: 'openai/gpt-4o', nombre: 'GPT-4o' })];
  assert.equal(resolveActiveModel('modelo/retirado', 'openai/gpt-4o', modelos), 'openai/gpt-4o');
  assert.equal(resolveActiveModel(null, 'openai/gpt-4o', modelos), 'openai/gpt-4o');
});

void test('resolveActiveModel usa el unico modelo de la lista y, si hay varios, ninguno', () => {
  assert.equal(resolveActiveModel(null, '', [modelo()]), 'openai/gpt-5');
  assert.equal(resolveActiveModel(null, '  ', [modelo(), modelo({ id: 'openai/gpt-4o' })]), '');
  assert.equal(resolveActiveModel(null, '', []), '');
  assert.equal(resolveActiveModel(null, '', undefined), '');
});

void test('los niveles admitidos empiezan por auto y no se inventan ni se repiten', () => {
  assert.deepEqual(nivelesAdmitidos(modelo()), ['auto', 'minimal', 'low', 'medium', 'high']);
  assert.deepEqual(nivelesAdmitidos(modelo({ niveles_pensamiento: [] })), ['auto']);
  assert.deepEqual(nivelesAdmitidos(modelo({ niveles_pensamiento: ['auto', 'low', 'low'] })), ['auto', 'low']);
  assert.deepEqual(nivelesAdmitidos(undefined), ['auto']);
});

void test('normalizeThinkingMode vuelve a auto si el nivel no lo admite el modelo', () => {
  assert.equal(normalizeThinkingMode('high', ['auto', 'low', 'medium', 'high']), 'high');
  assert.equal(normalizeThinkingMode('minimal', ['auto', 'low']), 'auto');
  assert.equal(normalizeThinkingMode('high', []), 'auto');
  assert.equal(normalizeThinkingMode('high', undefined), 'auto');
  assert.equal(normalizeThinkingMode(null, ['auto', 'high']), 'auto');
  assert.equal(normalizeThinkingMode('auto', ['auto']), 'auto');
});

void test('el filtrado busca por id y por nombre, y sin texto devuelve todo', () => {
  const catalogo = [modelo(), modelo({ id: 'anthropic/claude', nombre: 'Claude' })];
  assert.equal(filtrarModelos(catalogo, '').length, 2);
  assert.deepEqual(filtrarModelos(catalogo, 'CLAUDE').map((item) => item.id), ['anthropic/claude']);
  assert.deepEqual(filtrarModelos(catalogo, 'gpt-5').map((item) => item.id), ['openai/gpt-5']);
  assert.equal(filtrarModelos(catalogo, '  ').length, 2);
  assert.deepEqual(filtrarModelos(null, 'x'), []);
});

void test('las etiquetas cortas del boton cubren todos los niveles', () => {
  assert.equal(etiquetaCortaNivelPensamiento('auto'), 'Auto');
  assert.equal(etiquetaCortaNivelPensamiento('off'), 'Desactivado');
  assert.equal(etiquetaCortaNivelPensamiento('minimal'), 'Mínimo');
  assert.equal(etiquetaCortaNivelPensamiento('low'), 'Bajo');
  assert.equal(etiquetaCortaNivelPensamiento('medium'), 'Medio');
  assert.equal(etiquetaCortaNivelPensamiento('high'), 'Alto');
  assert.equal(etiquetaCortaNivelPensamiento('xhigh'), 'Muy alto');
  assert.equal(etiquetaCortaNivelPensamiento('max'), 'Máximo');
  assert.equal(etiquetaCortaNivelPensamiento('on'), 'Activado');
  assert.equal(etiquetaCortaNivelPensamiento('experimental'), 'experimental');
  assert.equal(etiquetaCortaNivelPensamiento(null), 'Auto');
});

void test('la etiqueta del modelo usa el nombre y marca los gratuitos', () => {
  assert.equal(etiquetaModelo(modelo()), 'GPT-5');
  assert.equal(etiquetaModelo(modelo({ nombre: '   ' })), 'openai/gpt-5');
  assert.equal(etiquetaModelo(modelo({ id: 'qwen/qwen3-coder:free', nombre: 'Qwen3 Coder', gratuito: true })), 'Qwen3 Coder (gratis)');
  assert.equal(etiquetaModelo(undefined), '');
});
