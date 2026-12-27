using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AtlasBalance.API.Constants;

namespace AtlasBalance.API.Services.IaConexiones;

public sealed record IaPeticion(
    IaProveedor Proveedor,
    string? BaseUrl,
    string Modelo,
    IaModeloInfo? Info,
    string Credencial,
    string Sistema,
    IReadOnlyList<string> MensajesUsuario,
    string Nivel,
    int MaxTokensRespuesta,
    double Temperatura,
    bool SinAjustes = false);

/// <summary>
/// Constructor unico de peticiones de IA: lo usan el chat y el planificador
/// semantico, para que no puedan divergir en cabeceras ni en el cuerpo.
/// </summary>
public static class IaPeticiones
{
    public static int ReservaRazonamiento(IaModeloInfo? info, string nivel)
    {
        var normalizado = NormalizarNivel(nivel);
        if (normalizado == "off" || info is null)
        {
            return 0;
        }

        // Sin niveles mas alla de auto el modelo no razona: no hay que reservar.
        var niveles = info.NivelesPensamiento;
        if (niveles is null || !niveles.Any(x => x != "auto"))
        {
            return 0;
        }

        // Excepcion: M3.1-Flash en auto envia "max" (comportamiento historico).
        if (string.Equals(info.Id, AiConfiguration.MiniMaxM31FlashModel, StringComparison.Ordinal) &&
            normalizado == "auto")
        {
            return 32000;
        }

        return normalizado switch
        {
            "minimal" or "low" => 2000,
            "auto" or "on" or "medium" => 8000,
            "high" => 16000,
            "xhigh" => 24000,
            "max" => 32000,
            _ => 0
        };
    }

    public static HttpRequestMessage Crear(IaPeticion peticion)
    {
        var proveedor = peticion.Proveedor;
        var nivel = NormalizarNivel(peticion.Nivel);
        // Los tokens de razonamiento consumen el tope de salida: sin reserva la
        // respuesta llega vacia.
        var tope = peticion.MaxTokensRespuesta + ReservaRazonamiento(peticion.Info, nivel);

        var ruta = proveedor.Protocolo switch
        {
            IaProtocolo.Responses => "responses",
            IaProtocolo.AnthropicMessages => "messages",
            _ => "chat/completions"
        };

        var request = new HttpRequestMessage(HttpMethod.Post, IaProveedores.CrearUri(proveedor, peticion.BaseUrl, ruta));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (proveedor.Protocolo == IaProtocolo.AnthropicMessages)
        {
            request.Headers.TryAddWithoutValidation("x-api-key", peticion.Credencial);
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        }
        else if (!string.IsNullOrWhiteSpace(peticion.Credencial))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peticion.Credencial);
        }

        if (proveedor.Id == "OPENROUTER")
        {
            request.Headers.TryAddWithoutValidation("X-OpenRouter-Title", "Atlas Balance");
            request.Headers.TryAddWithoutValidation("X-Title", "Atlas Balance");
        }

        var cuerpo = proveedor.Protocolo switch
        {
            IaProtocolo.Responses => ConstruirResponses(peticion, nivel),
            IaProtocolo.AnthropicMessages => ConstruirAnthropic(peticion, nivel, tope),
            _ => ConstruirChatCompletions(peticion, nivel, tope)
        };

        request.Content = new StringContent(JsonSerializer.Serialize(cuerpo), Encoding.UTF8, "application/json");
        return request;
    }

    /// <summary>
    /// Convierte la respuesta de Responses y de Anthropic a la forma
    /// chat/completions que ya entiende ParseProviderResponse.
    /// </summary>
    public static string NormalizarRespuesta(IaProtocolo protocolo, string payload)
    {
        if (protocolo == IaProtocolo.ChatCompletions || string.IsNullOrWhiteSpace(payload))
        {
            return payload;
        }

        return protocolo == IaProtocolo.Responses
            ? NormalizarResponses(payload)
            : NormalizarAnthropic(payload);
    }

    private static Dictionary<string, object?> ConstruirChatCompletions(IaPeticion peticion, string nivel, int tope)
    {
        var payload = new Dictionary<string, object?>();
        var proveedor = peticion.Proveedor;

        if (proveedor.Id == "OPENROUTER")
        {
            var runtimeModel = AiConfiguration.ResolveOpenRouterRuntimeModel(peticion.Modelo);
            payload["model"] = runtimeModel;

            if (!peticion.SinAjustes)
            {
                object razonamiento = nivel switch
                {
                    "minimal" => new { effort = "minimal" },
                    "low" => new { effort = "low" },
                    "medium" => new { effort = "medium" },
                    "high" => new { effort = "high" },
                    "xhigh" => new { effort = "xhigh" },
                    "max" => new { effort = "max" },
                    "off" => new { effort = "none" },
                    _ => new { exclude = true }
                };

                payload["reasoning"] = razonamiento;
                payload["temperature"] = peticion.Temperatura;
            }

            payload["max_tokens"] = tope;
            payload["stream"] = false;
            payload["messages"] = ConstruirMensajes(peticion);

            var privacidad = AiConfiguration.OpenRouterPrivacyProvider("OPENROUTER", runtimeModel);
            if (privacidad is not null)
            {
                payload["provider"] = privacidad;
            }

            return payload;
        }

        if (proveedor.Id == "MINIMAX")
        {
            payload["model"] = peticion.Modelo;

            if (!peticion.SinAjustes)
            {
                if (string.Equals(peticion.Modelo, AiConfiguration.MiniMaxM31FlashModel, StringComparison.Ordinal))
                {
                    payload["reasoning_effort"] = nivel == "auto" ? "max" : nivel;
                }
                else if (string.Equals(peticion.Modelo, AiConfiguration.MiniMaxM3Model, StringComparison.Ordinal))
                {
                    // M3 en auto no pide pensar: se envia disabled, como hasta ahora.
                    payload["thinking"] = new { type = nivel == "on" ? "adaptive" : "disabled" };
                }

                payload["temperature"] = peticion.Temperatura;
            }

            payload["reasoning_split"] = true;
            payload["max_completion_tokens"] = tope;
            payload["stream"] = false;
            payload["messages"] = ConstruirMensajesUnidos(peticion);
            return payload;
        }

        if (proveedor.Id == "OPENAI")
        {
            payload["model"] = peticion.Modelo;
            // Los modelos de razonamiento de OpenAI rechazan max_tokens.
            payload["max_completion_tokens"] = tope;

            if (!peticion.SinAjustes)
            {
                if (nivel != "auto")
                {
                    payload["reasoning_effort"] = nivel == "off" ? "none" : nivel;
                }

                if (peticion.Info?.AdmiteTemperatura == true)
                {
                    payload["temperature"] = peticion.Temperatura;
                }
            }

            payload["stream"] = false;
            payload["messages"] = ConstruirMensajes(peticion);
            return payload;
        }

        payload["model"] = peticion.Modelo;
        payload["max_tokens"] = tope;

        if (!peticion.SinAjustes)
        {
            if (nivel != "auto")
            {
                payload["reasoning_effort"] = nivel == "off" ? "none" : nivel;
            }

            if (peticion.Info?.AdmiteTemperatura != false)
            {
                payload["temperature"] = peticion.Temperatura;
            }
        }

        payload["stream"] = false;
        payload["messages"] = ConstruirMensajes(peticion);
        return payload;
    }

    private static Dictionary<string, object?> ConstruirResponses(IaPeticion peticion, string nivel)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = peticion.Modelo,
            ["instructions"] = peticion.Sistema,
            ["input"] = peticion.MensajesUsuario.Select(x => new { role = "user", content = x }).ToArray(),
            ["store"] = false,
            ["stream"] = true
        };

        if (!peticion.SinAjustes && nivel != "auto")
        {
            payload["reasoning"] = new { effort = nivel == "off" ? "none" : nivel };
        }

        return payload;
    }

    private static Dictionary<string, object?> ConstruirAnthropic(IaPeticion peticion, string nivel, int tope)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = peticion.Modelo,
            ["max_tokens"] = tope,
            ["system"] = peticion.Sistema,
            ["messages"] = new object[] { new { role = "user", content = UnirMensajes(peticion) } }
        };

        if (!peticion.SinAjustes)
        {
            if (nivel is not ("auto" or "off"))
            {
                payload["output_config"] = new { effort = nivel };
            }

            if (nivel == "off")
            {
                payload["thinking"] = new { type = "disabled" };
            }
        }

        return payload;
    }

    private static object[] ConstruirMensajes(IaPeticion peticion)
    {
        var mensajes = new List<object> { new { role = "system", content = peticion.Sistema } };
        foreach (var mensaje in peticion.MensajesUsuario)
        {
            mensajes.Add(new { role = "user", content = mensaje });
        }

        return mensajes.ToArray();
    }

    private static object[] ConstruirMensajesUnidos(IaPeticion peticion) =>
    [
        new { role = "system", content = peticion.Sistema },
        new { role = "user", content = UnirMensajes(peticion) }
    ];

    private static string UnirMensajes(IaPeticion peticion) => string.Join("\n\n", peticion.MensajesUsuario);

    private static string NormalizarResponses(string payload)
    {
        var lineas = payload.ReplaceLineEndings("\n").Split('\n');
        var esSse = lineas.Any(x => x.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase));
        if (!esSse)
        {
            return NormalizarJsonError(payload);
        }

        var textoSalida = new StringBuilder();
        var textoDone = new StringBuilder();
        var textoDelta = new StringBuilder();
        string? modelo = null;
        var tokensEntrada = 0;
        var tokensSalida = 0;
        string? motivoIncompleto = null;
        string? codigoError = null;
        string? mensajeError = null;
        var terminal = false;

        foreach (var linea in lineas)
        {
            var recortada = linea.Trim();
            if (!recortada.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var datos = recortada["data:".Length..].Trim();
            if (datos.Length == 0 || datos.Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            JsonDocument documento;
            try
            {
                documento = JsonDocument.Parse(datos);
            }
            catch (JsonException)
            {
                continue;
            }

            using (documento)
            {
                var root = documento.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !ObtenerTexto(root, "type", out var tipo))
                {
                    continue;
                }

                switch (tipo)
                {
                    case "response.completed":
                    case "response.incomplete":
                        terminal = true;
                        if (root.TryGetProperty("response", out var respuesta) && respuesta.ValueKind == JsonValueKind.Object)
                        {
                            if (ObtenerTexto(respuesta, "model", out var modeloRespuesta))
                            {
                                modelo = modeloRespuesta;
                            }

                            if (respuesta.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                            {
                                tokensEntrada = ObtenerEntero(usage, "input_tokens") ?? tokensEntrada;
                                tokensSalida = ObtenerEntero(usage, "output_tokens") ?? tokensSalida;
                            }

                            if (respuesta.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var elemento in output.EnumerateArray())
                                {
                                    if (elemento.ValueKind != JsonValueKind.Object ||
                                        !elemento.TryGetProperty("content", out var contenido) ||
                                        contenido.ValueKind != JsonValueKind.Array)
                                    {
                                        continue;
                                    }

                                    foreach (var bloque in contenido.EnumerateArray())
                                    {
                                        if (bloque.ValueKind == JsonValueKind.Object &&
                                            ObtenerTexto(bloque, "type", out var tipoBloque) &&
                                            tipoBloque == "output_text" &&
                                            ObtenerTexto(bloque, "text", out var textoBloque))
                                        {
                                            textoSalida.Append(textoBloque);
                                        }
                                    }
                                }
                            }

                            if (tipo == "response.incomplete" &&
                                respuesta.TryGetProperty("incomplete_details", out var detalles) &&
                                detalles.ValueKind == JsonValueKind.Object &&
                                ObtenerTexto(detalles, "reason", out var motivo))
                            {
                                motivoIncompleto = motivo;
                            }
                        }

                        break;

                    case "response.failed":
                        terminal = true;
                        mensajeError = "ChatGPT devolvio un error.";
                        if (root.TryGetProperty("response", out var fallida) &&
                            fallida.ValueKind == JsonValueKind.Object &&
                            fallida.TryGetProperty("error", out var errorFallida) &&
                            errorFallida.ValueKind == JsonValueKind.Object)
                        {
                            codigoError = ObtenerTexto(errorFallida, "code", out var codigo) ? codigo : null;
                            mensajeError = ObtenerTexto(errorFallida, "message", out var mensaje) ? mensaje : mensajeError;
                        }

                        break;

                    case "error":
                        terminal = true;
                        codigoError = ObtenerTexto(root, "code", out var codigoEvento) ? codigoEvento : null;
                        mensajeError = ObtenerTexto(root, "message", out var mensajeEvento) ? mensajeEvento : null;
                        break;

                    case "response.output_text.done":
                        if (ObtenerTexto(root, "text", out var textoEventoDone))
                        {
                            textoDone.Append(textoEventoDone);
                        }

                        break;

                    case "response.output_text.delta":
                        if (ObtenerTexto(root, "delta", out var delta))
                        {
                            textoDelta.Append(delta);
                        }

                        break;
                }
            }
        }

        if (codigoError is not null || mensajeError is not null)
        {
            return ConstruirError(codigoError ?? "error", mensajeError ?? "ChatGPT devolvio un error.");
        }

        if (!terminal)
        {
            return ConstruirError(
                "stream_interrupted",
                "La respuesta de ChatGPT se corto antes de completarse. Reintenta la consulta.");
        }

        var texto = textoSalida.Length > 0
            ? textoSalida.ToString()
            : textoDone.Length > 0
                ? textoDone.ToString()
                : textoDelta.ToString();

        var finishReason = motivoIncompleto is null
            ? "stop"
            : motivoIncompleto.Contains("content_filter", StringComparison.OrdinalIgnoreCase)
                ? "content_filter"
                : "length";

        return ConstruirRespuestaChat(modelo, texto, finishReason, tokensEntrada, tokensSalida);
    }

    private static string NormalizarAnthropic(string payload)
    {
        JsonDocument documento;
        try
        {
            documento = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return payload;
        }

        using (documento)
        {
            var root = documento.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return payload;
            }

            if (ObtenerTexto(root, "type", out var tipo) &&
                tipo == "error" &&
                root.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object)
            {
                var codigo = ObtenerTexto(error, "type", out var tipoError) ? tipoError : null;
                var mensaje = ObtenerTexto(error, "message", out var textoError) ? textoError : null;
                return ConstruirError(codigo ?? "error", mensaje ?? "Anthropic devolvio un error.");
            }

            var texto = new StringBuilder();
            if (root.TryGetProperty("content", out var contenido) && contenido.ValueKind == JsonValueKind.Array)
            {
                foreach (var bloque in contenido.EnumerateArray())
                {
                    // Los bloques thinking no forman parte de la respuesta visible.
                    if (bloque.ValueKind == JsonValueKind.Object &&
                        ObtenerTexto(bloque, "type", out var tipoBloque) &&
                        tipoBloque == "text" &&
                        ObtenerTexto(bloque, "text", out var textoBloque))
                    {
                        texto.Append(textoBloque);
                    }
                }
            }

            var finishReason = ObtenerTexto(root, "stop_reason", out var stopReason) switch
            {
                true when stopReason == "max_tokens" => "length",
                true when stopReason == "refusal" => "content_filter",
                _ => "stop"
            };

            var tokensEntrada = 0;
            var tokensSalida = 0;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                tokensEntrada = ObtenerEntero(usage, "input_tokens") ?? 0;
                tokensSalida = ObtenerEntero(usage, "output_tokens") ?? 0;
            }

            var modelo = ObtenerTexto(root, "model", out var modeloRespuesta) ? modeloRespuesta : null;
            return ConstruirRespuestaChat(modelo, texto.ToString(), finishReason, tokensEntrada, tokensSalida);
        }
    }

    /// <summary>
    /// Payloads JSON que no son SSE: solo se reescriben los que son un error.
    /// </summary>
    private static string NormalizarJsonError(string payload)
    {
        JsonDocument documento;
        try
        {
            documento = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return payload;
        }

        using (documento)
        {
            var root = documento.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return payload;
            }

            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    return ConstruirError("error", error.GetString() ?? "ChatGPT devolvio un error.");
                }

                if (error.ValueKind == JsonValueKind.Object)
                {
                    var codigo = ObtenerTexto(error, "code", out var codigoError) ? codigoError : null;
                    var mensaje = ObtenerTexto(error, "message", out var mensajeError) ? mensajeError : null;
                    return ConstruirError(codigo ?? "error", mensaje ?? "ChatGPT devolvio un error.");
                }
            }

            if (root.TryGetProperty("detail", out var detalle))
            {
                if (detalle.ValueKind == JsonValueKind.String)
                {
                    return ConstruirError("error", detalle.GetString() ?? "ChatGPT devolvio un error.");
                }

                if (detalle.ValueKind == JsonValueKind.Object)
                {
                    var codigo = ObtenerTexto(detalle, "code", out var codigoDetalle) ? codigoDetalle : null;
                    var mensaje = ObtenerTexto(detalle, "message", out var mensajeDetalle) ? mensajeDetalle : null;
                    return ConstruirError(codigo ?? "error", mensaje ?? "ChatGPT devolvio un error.");
                }
            }

            return payload;
        }
    }

    private static string ConstruirRespuestaChat(
        string? modelo,
        string contenido,
        string finishReason,
        int tokensEntrada,
        int tokensSalida) =>
        JsonSerializer.Serialize(new
        {
            model = modelo,
            choices = new[]
            {
                new
                {
                    finish_reason = finishReason,
                    message = new { content = contenido }
                }
            },
            usage = new { prompt_tokens = tokensEntrada, completion_tokens = tokensSalida }
        });

    private static string ConstruirError(string codigo, string mensaje) =>
        JsonSerializer.Serialize(new { error = new { code = codigo, message = mensaje } });

    private static string NormalizarNivel(string? nivel)
    {
        if (string.IsNullOrWhiteSpace(nivel))
        {
            return "auto";
        }

        return nivel.Trim().ToLowerInvariant();
    }

    private static bool ObtenerTexto(JsonElement elemento, string propiedad, out string? valor)
    {
        valor = null;
        if (elemento.ValueKind != JsonValueKind.Object ||
            !elemento.TryGetProperty(propiedad, out var propiedadElemento) ||
            propiedadElemento.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        valor = propiedadElemento.GetString();
        return true;
    }

    private static int? ObtenerEntero(JsonElement elemento, string propiedad)
    {
        if (elemento.ValueKind != JsonValueKind.Object ||
            !elemento.TryGetProperty(propiedad, out var propiedadElemento) ||
            propiedadElemento.ValueKind != JsonValueKind.Number ||
            !propiedadElemento.TryGetInt32(out var valor))
        {
            return null;
        }

        return valor;
    }
}
