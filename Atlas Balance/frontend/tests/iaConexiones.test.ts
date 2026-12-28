import assert from 'node:assert/strict';
import test from 'node:test';
import {
  etiquetaEstadoConexion,
  etiquetaNivelPensamiento,
  opcionesNivelPensamiento,
} from '../src/utils/iaConexiones.js';
import type { IaConexionModelo } from '../src/types/index.js';

// V-03.04: no hay conexiones personales ni modelo por conexion; aqui solo
// quedan las etiquetas que se pintan en la tarjeta y en el chat.

const modelo = (over: Partial<IaConexionModelo> = {}): IaConexionModelo => ({
  id: 'openai/gpt-4o-mini',
  nombre: 'GPT-4o mini',
  niveles_pensamiento: ['low', 'medium', 'high'],
  nivel_predeterminado: 'medium',
  origen_niveles: 'proveedor',
  ...over,
});

void test('las etiquetas de nivel cubren los valores canonicos', () => {
  assert.equal(etiquetaNivelPensamiento('auto'), 'Esfuerzo automático');
  assert.equal(etiquetaNivelPensamiento('off'), 'Pensamiento desactivado');
  assert.equal(etiquetaNivelPensamiento('minimal'), 'Esfuerzo mínimo');
  assert.equal(etiquetaNivelPensamiento('low'), 'Esfuerzo bajo');
  assert.equal(etiquetaNivelPensamiento('medium'), 'Esfuerzo medio');
  assert.equal(etiquetaNivelPensamiento('high'), 'Esfuerzo alto');
  assert.equal(etiquetaNivelPensamiento('xhigh'), 'Esfuerzo muy alto');
  assert.equal(etiquetaNivelPensamiento('max'), 'Esfuerzo máximo');
  assert.equal(etiquetaNivelPensamiento('on'), 'Pensamiento activado');
});

void test('un nivel desconocido se muestra tal cual y uno vacio cae en auto', () => {
  assert.equal(etiquetaNivelPensamiento('experimental'), 'experimental');
  assert.equal(etiquetaNivelPensamiento(''), 'Esfuerzo automático');
  assert.equal(etiquetaNivelPensamiento(null), 'Esfuerzo automático');
});

void test('las opciones de nivel empiezan siempre por auto y no se inventan niveles', () => {
  assert.deepEqual(
    opcionesNivelPensamiento(modelo()).map((opcion) => opcion.value),
    ['auto', 'low', 'medium', 'high'],
  );
  assert.deepEqual(
    opcionesNivelPensamiento(modelo({ niveles_pensamiento: [] })).map((opcion) => opcion.value),
    ['auto'],
  );
  assert.deepEqual(
    opcionesNivelPensamiento(undefined).map((opcion) => opcion.value),
    ['auto'],
  );
  // Un nivel repetido no aparece dos veces.
  assert.deepEqual(
    opcionesNivelPensamiento(modelo({ niveles_pensamiento: ['auto', 'low', 'low'] })).map((opcion) => opcion.value),
    ['auto', 'low'],
  );
});

void test('las opciones valen tambien para un modelo de /ia/config', () => {
  // El chat pasa el modelo elegido de /ia/config, que no trae origen_niveles.
  assert.deepEqual(opcionesNivelPensamiento({ niveles_pensamiento: ['minimal', 'high'] }), [
    { value: 'auto', label: 'Esfuerzo automático' },
    { value: 'minimal', label: 'Esfuerzo mínimo' },
    { value: 'high', label: 'Esfuerzo alto' },
  ]);
});

void test('el estado se anuncia con texto', () => {
  assert.equal(etiquetaEstadoConexion('conectada'), 'Conectada');
  assert.equal(etiquetaEstadoConexion('requiere_reautenticacion'), 'Requiere volver a autenticar');
  assert.equal(etiquetaEstadoConexion('error'), 'Error');
  assert.equal(etiquetaEstadoConexion(undefined), 'Error');
});
