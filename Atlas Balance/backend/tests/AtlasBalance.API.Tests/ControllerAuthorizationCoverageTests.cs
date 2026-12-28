using System.Reflection;
using FluentAssertions;
using AtlasBalance.API.Controllers;
using AtlasBalance.Watchdog.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace AtlasBalance.API.Tests;

// V-03.01: guardarrail de IDOR en defensa en profundidad. La FallbackPolicy de
// Program.cs protege cualquier endpoint nuevo que olvide [Authorize]. Estos
// tests mantienen la declaracion explicita por controller/accion para que un
// olvido siga siendo visible en la revision y para justificar las excepciones.
public sealed class ControllerAuthorizationCoverageTests
{
    // La integracion declara [AllowAnonymous] porque la protege
    // IntegrationAuthMiddleware con Bearer token propio (deny-by-default, ver
    // IntegrationAuthMiddleware.cs:115 y TokenAllowsEndpoint). Si se anade otro
    // controller con autenticacion fuera de ASP.NET, hay que justificarlo aqui.
    private static readonly HashSet<string> ControllersProtegidosPorMiddleware =
    [
        nameof(IntegrationOpenClawController)
    ];

    [Fact]
    public void Integration_OpenClaw_Debe_Declarar_AllowAnonymous_Para_Dejar_Actuar_Al_Middleware()
    {
        typeof(IntegrationOpenClawController)
            .GetCustomAttribute<AllowAnonymousAttribute>()
            .Should().NotBeNull();
    }

    [Fact]
    public void Hangfire_Dashboard_No_Debe_Declarar_AllowAnonymous()
    {
        var programPath = TestSourceLocator.Find("AtlasBalance.API", "Program.cs");
        var program = File.ReadAllText(programPath);
        var lineas = program
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .ToList();

        var llamadas = lineas
            .Select((line, index) => (Linea: line, Index: index))
            .Where(x => x.Linea.Contains("MapHangfireDashboard", StringComparison.Ordinal))
            .ToList();

        llamadas.Should().NotBeEmpty("Program.cs debe mapear el dashboard de Hangfire");

        // La llamada puede partirse en varias lineas al reformatear: se comprueba
        // la sentencia completa, desde la linea que la abre hasta su ';'.
        foreach (var (_, index) in llamadas)
        {
            var sentencia = lineas[index];
            var i = index;
            while (!sentencia.EndsWith(';') && ++i < lineas.Count)
            {
                sentencia += " " + lineas[i];
            }

            sentencia.Should().NotContain(
                "AllowAnonymous",
                "el dashboard de Hangfire no debe quedar accesible sin autenticacion");
        }
    }

    [Fact]
    public void Toda_Accion_De_Controller_Debe_Declarar_Autorizacion_Explicita()
    {
        var sinAutorizacion = new List<string>();

        foreach (var controller in GetControllerTypes())
        {
            if (ControllersProtegidosPorMiddleware.Contains(controller.Name))
            {
                continue;
            }

            var claseDeclara = DeclaraAutorizacion(controller);

            foreach (var action in GetActionMethods(controller))
            {
                if (claseDeclara || DeclaraAutorizacion(action))
                {
                    continue;
                }

                sinAutorizacion.Add($"{controller.Name}.{action.Name}");
            }
        }

        sinAutorizacion.Should().BeEmpty(
            "toda accion debe llevar [Authorize] o [AllowAnonymous] explicito, aunque la FallbackPolicy " +
            "proteja por defecto: las excepciones deben quedar justificadas y visibles");
    }

    [Fact]
    public void Todo_Controller_Debe_Declarar_Autorizacion_A_Nivel_De_Clase_O_Estar_Justificado()
    {
        var sinAtributoDeClase = GetControllerTypes()
            .Where(c => !DeclaraAutorizacion(c))
            .Select(c => c.Name)
            .Where(nombre => !ControllersProtegidosPorMiddleware.Contains(nombre))
            .ToList();

        // AuthController es el caso legitimo: mezcla endpoints anonimos (login,
        // refresh, mfa/verify, logout) con endpoints autenticados, asi que no
        // puede declarar el atributo en la clase y lo declara accion por accion.
        // El test anterior ya garantiza que no se le escapa ninguna.
        sinAtributoDeClase.Should().BeEquivalentTo(
            [nameof(AuthController)],
            "un controller sin atributo de clase depende de que cada accion se acuerde del suyo");
    }

    [Fact]
    public void Ningun_Endpoint_Anonimo_Debe_Aceptar_Un_Id_De_Recurso_En_La_Ruta()
    {
        var anonimosConId = new List<string>();

        foreach (var controller in GetControllerTypes())
        {
            if (ControllersProtegidosPorMiddleware.Contains(controller.Name))
            {
                continue;
            }

            var claseAnonima = controller.GetCustomAttribute<AllowAnonymousAttribute>() is not null;
            var rutaClase = controller.GetCustomAttribute<RouteAttribute>()?.Template;

            foreach (var action in GetActionMethods(controller))
            {
                var esAnonima = action.GetCustomAttribute<AllowAnonymousAttribute>() is not null ||
                                (claseAnonima && action.GetCustomAttribute<AuthorizeAttribute>() is null);
                if (!esAnonima)
                {
                    continue;
                }

                // La ruta real es la de la clase + la de la accion: el id puede
                // estar en cualquiera de las dos.
                var plantillasAccion = action.GetCustomAttributes<RouteAttribute>()
                    .Select(a => a.Template)
                    .Concat(action.GetCustomAttributes<HttpMethodAttribute>().Select(a => a.Template))
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToList();

                if (plantillasAccion.Count == 0)
                {
                    plantillasAccion.Add(string.Empty);
                }

                var rutas = plantillasAccion
                    .Select(plantilla => $"{rutaClase}/{plantilla}")
                    .ToList();

                if (rutas.Any(ruta => ruta.Contains('{')))
                {
                    anonimosConId.Add($"{controller.Name}.{action.Name}");
                }
            }
        }

        anonimosConId.Should().BeEmpty(
            "un endpoint anonimo con un id en la ruta es IDOR directo: cualquiera puede " +
            "enumerar el recurso sin credenciales");
    }

    // El Watchdog no usa el pipeline de autorizacion de la API: lo protege el
    // middleware del secreto compartido. Un controller nuevo alli no pasa por el
    // guardarrail de arriba, asi que la lista es cerrada y justificada.
    [Fact]
    public void Watchdog_Solo_Debe_Exponer_El_Controller_Protegido_Por_El_Secreto()
    {
        var controllers = typeof(WatchdogController).Assembly
            .GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ControllerBase).IsAssignableFrom(t))
            .Select(t => t.Name)
            .OrderBy(nombre => nombre, StringComparer.Ordinal)
            .ToList();

        controllers.Should().BeEquivalentTo(
            [nameof(WatchdogController)],
            "el Watchdog no declara [Authorize]: cada controller nuevo hay que justificarlo aqui");

        var programPath = TestSourceLocator.Find("AtlasBalance.Watchdog", "Program.cs");
        var program = File.ReadAllText(programPath);

        program.Should().Contain("ListenLocalhost", "el Watchdog no debe escuchar fuera de localhost");
        program.Should().Contain("X-Watchdog-Secret", "el Watchdog debe seguir validando el secreto compartido");
    }

    private static IEnumerable<Type> GetControllerTypes()
    {
        return typeof(AuthController).Assembly
            .GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ControllerBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name);
    }

    private static IEnumerable<MethodInfo> GetActionMethods(Type controller)
    {
        // DeclaredOnly dejaba fuera las acciones heredadas de un controller base
        // propio: se recorre la jerarquia hasta ControllerBase/Controller/object.
        var tiposPropios = new List<Type>();
        for (var tipo = controller;
             tipo is not null && tipo != typeof(ControllerBase) && tipo != typeof(Controller) && tipo != typeof(object);
             tipo = tipo.BaseType)
        {
            tiposPropios.Add(tipo);
        }

        return tiposPropios
            .SelectMany(tipo => tipo.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => !m.IsSpecialName && m.GetCustomAttributes<HttpMethodAttribute>().Any());
    }

    private static bool DeclaraAutorizacion(MemberInfo member)
    {
        return member.GetCustomAttribute<AuthorizeAttribute>() is not null ||
               member.GetCustomAttribute<AllowAnonymousAttribute>() is not null;
    }
}
