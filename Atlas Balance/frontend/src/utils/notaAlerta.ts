// La nota de alerta solo se guarda cuando el texto ha cambiado respecto al
// valor conocido (el que devolvio el servidor). Si el usuario entra y sale del
// campo sin escribir nada, no hay que lanzar un PATCH que no cambia nada.
export function notaAlertaCambiada(notaConocida: string | null | undefined, notaActual: string): boolean {
  return notaActual !== (notaConocida ?? '');
}

// Borrador local de la nota de alerta: solo existe mientras el usuario edita.
export interface BorradorNotaAlerta {
  /** Texto que el usuario tiene en el campo. */
  valor: string;
  /** Valor del servidor cuando empezo a editar. */
  base: string;
}

export function crearBorradorNotaAlerta(
  notaServidor: string | null | undefined,
  valor: string,
  baseConocida?: string
): BorradorNotaAlerta {
  return { valor, base: baseConocida ?? notaServidor ?? '' };
}

// El borrador sigue vigente mientras el servidor no cambie el valor que el
// usuario tenia delante al empezar a editar:
// - guardado correcto: el servidor devuelve lo enviado (cambia respecto a la
//   base) y el borrador cae, el campo pasa a mostrar la nota del servidor;
// - guardado fallido: el servidor no cambia y lo escrito se conserva para
//   poder reintentar;
// - otro usuario pisa la nota: el servidor cambia y el borrador cae, para no
//   pisarla en silencio con un texto viejo.
export function borradorNotaAlertaVigente(
  borrador: BorradorNotaAlerta,
  notaServidor: string | null | undefined
): boolean {
  return (notaServidor ?? '') === borrador.base;
}
