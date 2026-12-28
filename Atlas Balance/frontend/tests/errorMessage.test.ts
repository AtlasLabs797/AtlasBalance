import test from 'node:test';
import assert from 'node:assert/strict';
import { AxiosError, type AxiosResponse } from 'axios';
import { extractErrorMessage } from '../src/utils/errorMessage.js';

// ImportacionPage pasa por aqui al confirmar un lote. Si falla la base de datos, el
// usuario tiene que leer el motivo del servidor y no "revisa las filas seleccionadas".
test('un 500 con mensaje del servidor muestra ese mensaje y no el de reserva', () => {
  const delServidor = 'No se pudo guardar la importación por un error interno de la base de datos.';
  const response = {
    status: 500,
    data: { error: delServidor, code: 'importacion_error_base_datos' },
  } as AxiosResponse;
  const error = new AxiosError('Request failed with status code 500', 'ERR_BAD_RESPONSE', undefined, undefined, response);

  assert.equal(extractErrorMessage(error, 'Revisa las filas seleccionadas.'), delServidor);
});
