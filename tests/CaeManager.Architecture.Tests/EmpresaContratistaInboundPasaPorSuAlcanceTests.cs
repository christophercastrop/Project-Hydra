using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using MediatR;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>O0-7 del plan Inbound (cierra la clase de H-1): todo Command de Inbound que escribe una Empresa contratista pasa por
/// <c>AlcanceEmpresasContratistas</c>.</b>
///
/// <para>
/// H-1 fue un alta de contrato de acceso que validaba la Empresa contratista solo con «existe en el Tenant»: un Gestor CAE con
/// una Asignación de Cartera acotada podía fijar como Empresa contratista una Empresa que el selector no le ofrecería. La
/// corrección (#2453) llevó <c>CrearContratoAccesoCommandHandler</c> a la misma regla que el selector y el alta mínima de
/// Empresa contratista. Este trinquete impide que un Command nuevo (o uno existente que cambie) vuelva a escribir una Empresa
/// contratista sin esa regla.
/// </para>
///
/// <para>
/// <b>Población.</b> Los handlers de un comando de escritura (<see cref="ICommandBase"/>) de cualquier carpeta de Application
/// (hoy solo los hay en Inbound, pero un Command de otro módulo que escribiera una Empresa contratista también entra) cuyo
/// <c>Handle</c> alcanza, por el IL compilado de Application, Domain, Infrastructure y Web (<see cref="GrafoDeLlamadasIl"/>),
/// un método que fija qué Empresa es la Empresa contratista (<see cref="EscriturasDeEmpresaContratista"/>): el setter de una
/// propiedad <c>EmpresaContratistaId</c> del agregado del contrato de acceso (<c>CaeManager.Domain.Inbound.ContratosAcceso</c>,
/// lo alcanza cualquier método que la asigne, se llame como se llame su parámetro), un método o constructor de ese agregado con
/// un parámetro <see cref="Guid"/> cuyo nombre contiene «empresa», o el alta de una Empresa contraparte
/// (<see cref="Empresa.CrearComoContraparte"/>). Se mide, no se escribe a mano: un Command nuevo que llegue a uno de esos
/// métodos entra solo.
/// </para>
///
/// <para>
/// <b>Qué cuenta como «pasa por el alcance».</b> Su <c>Handle</c> alcanza <c>AlcanceEmpresasContratistas.IdsElegiblesAsync</c>
/// (qué Empresas puede elegir quien escribe) <b>y</b> uno de los métodos que deciden con esa lista
/// (<c>Elegibles</c>, <c>Acotar</c> o <c>EsElegibleAsync</c>). Un handler de la población que no lo haga tiene que estar en
/// <see cref="Exentos"/> con su motivo; la lista solo puede encoger.
/// </para>
///
/// <para>
/// <b>Lo que esto NO demuestra.</b> (1) Que la decisión se tome antes de escribir, sobre la misma Empresa que se escribe y en
/// todas las ramas: lo prueban los tests de Application de cada handler (<c>CrearContratoAccesoAlcanceContratistaTests</c> y
/// los del alta mínima). (2) Nada de una petición enviada por <see cref="IMediator"/>: un Command que delega el alta en otro
/// (la importación masiva en <c>DarDeAltaEmpresaContratistaCommand</c>) no alcanza la escritura por el IL, así que no entra
/// en la población; su garantía es la del Command al que delega. (3) Nada de RLS ni del aislamiento entre Tenants
/// (Propiedad ≠ Operación): esto mira solo el plano de Operación, la Asignación de Cartera de quien escribe. (4) Nada de los
/// seeders, que no son Commands. (5) Una escritura directa del campo de respaldo (una propiedad de solo lectura asignada en
/// el constructor) no pasa por un setter: la cubre el criterio del parámetro «empresa» solo si el constructor lo tiene.
/// </para>
/// </summary>
public class EmpresaContratistaInboundPasaPorSuAlcanceTests
{
    private const string NombreAlcance = "CaeManager.Application.Inbound.ContratosAcceso.AlcanceEmpresasContratistas";

    /// <summary>
    /// Handlers de la población que no pasan por el alcance de Empresas contratistas, con su motivo. Vacía al crear el
    /// trinquete (medido sobre <c>origin/main</c> <c>614319c5e</c>, 2026-12-02); una entrada nueva exige un motivo que no sea
    /// «todavía no lo hace»: eso se corrige en el handler.
    /// </summary>
    private static readonly Dictionary<string, string> Exentos = new(StringComparer.Ordinal);

    /// <summary>
    /// Los handlers que hoy escriben una Empresa contratista. Control positivo de la población: si la reflexión o el grafo
    /// dejaran de verlos, el trinquete quedaría en verde sin mirar nada.
    /// </summary>
    private static readonly string[] PoblacionConocida =
    [
        "Inbound.ContratosAcceso.Commands.CrearContratoAcceso.CrearContratoAccesoCommandHandler",
        "Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista.DarDeAltaEmpresaContratistaCommandHandler",
    ];

    /// <summary>
    /// Control negativo del criterio «pasa por el alcance»: un Command del contrato de acceso que no elige Empresa contratista
    /// y no llama a AlcanceEmpresasContratistas. Si el criterio diera verdadero para él, daría verdadero para cualquiera.
    /// </summary>
    private const string NoPasaPorElAlcance =
        "Inbound.ContratosAcceso.Commands.VincularTenantContratista.VincularTenantContratistaCommandHandler";

    private static readonly Lazy<Medida> MedidaActual = new(Medir);

    [Fact]
    public void La_poblacion_incluye_los_handlers_que_hoy_escriben_una_Empresa_contratista()
    {
        var medida = MedidaActual.Value;

        medida.Objetivos.Should().Contain(m => m.Name == "set_EmpresaContratistaId" && m.DeclaringType == typeof(ContratoAcceso),
            "el setter de la Empresa contratista del contrato lo alcanza todo método que la fije, se llame como se llame su parámetro");
        medida.Objetivos.Should().Contain(m => m.Name == nameof(ContratoAcceso.Crear) && m.DeclaringType == typeof(ContratoAcceso));
        medida.Objetivos.Should().Contain(m => m.Name == nameof(Empresa.CrearComoContraparte),
            "el alta de una Empresa contraparte es la otra forma de escribir una Empresa contratista");
        medida.Handlers.Keys.Should().Contain(PoblacionConocida,
            "si el grafo de IL dejara de ver estas escrituras, el trinquete no miraría nada");
        medida.Handlers.Keys.Should().NotContain(NoPasaPorElAlcance,
            "vincular el Tenant de la Empresa contratista no cambia de Empresa: si entrara, el criterio de escritura sería demasiado ancho");
    }

    [Fact]
    public void El_criterio_distingue_pasar_por_el_alcance_de_no_pasar()
    {
        var medida = MedidaActual.Value;

        foreach (var conocido in PoblacionConocida)
        {
            medida.Handlers[conocido].PasaPorElAlcance.Should().BeTrue($"{conocido} decide con AlcanceEmpresasContratistas");
            medida.Handlers[conocido].CaminoEscritura.Should().NotBeEmpty();
        }

        medida.PasaPorElAlcanceDeTodos.Should().ContainKey(NoPasaPorElAlcance)
            .WhoseValue.Should().BeFalse("si el criterio diera verdadero sin llamar al alcance, el trinquete no vería nada");
    }

    [Fact]
    public void Todo_Command_que_escribe_una_Empresa_contratista_pasa_por_su_alcance()
    {
        var medida = MedidaActual.Value;

        var sinAlcance = medida.Handlers
            .Where(h => !h.Value.PasaPorElAlcance && !Exentos.ContainsKey(h.Key))
            .Select(h => $"{h.Key} (escribe por: {string.Join(" > ", h.Value.CaminoEscritura)})")
            .Order(StringComparer.Ordinal);

        string.Join("\n", sinAlcance).Should().BeEmpty(
            "un Command de Inbound que fija una Empresa contratista tiene que decidir con AlcanceEmpresasContratistas " +
            "(IdsElegiblesAsync y Elegibles, Acotar o EsElegibleAsync), la misma regla que el selector; si no, un Gestor CAE " +
            "con cartera acotada fija una Empresa que el selector no le ofrecería (H-1). Corrige el handler; Exentos solo " +
            "admite un motivo que no sea «todavía no lo hace»");
    }

    [Fact]
    public void Exentos_solo_lista_handlers_de_la_poblacion_que_no_pasan_por_el_alcance()
    {
        var medida = MedidaActual.Value;

        var obsoletos = Exentos.Keys
            .Where(clave => !medida.Handlers.TryGetValue(clave, out var h) || h.PasaPorElAlcance)
            .Order(StringComparer.Ordinal);

        string.Join("\n", obsoletos).Should().BeEmpty(
            "una exención de un handler que ya no escribe una Empresa contratista, o que ya pasa por el alcance, se quita: " +
            "si se queda, el día que el handler pierda la llamada no se vería");
    }

    [Fact]
    public void El_grafo_no_tiene_referencias_sin_resolver()
    {
        var medida = MedidaActual.Value;

        // Una arista perdida puede esconder una escritura (falso «no escribe»: el handler sale de la población sin que nadie
        // lo vea) o una llamada al alcance.
        string.Join("\n", medida.Irresolubles).Should().BeEmpty();
    }

    private sealed record HandlerMedido(bool PasaPorElAlcance, IReadOnlyList<string> CaminoEscritura);

    private sealed record Medida(
        IReadOnlyCollection<MethodBase> Objetivos,
        IReadOnlyDictionary<string, HandlerMedido> Handlers,
        IReadOnlyDictionary<string, bool> PasaPorElAlcanceDeTodos,
        IReadOnlyList<string> Irresolubles);

    private static Medida Medir()
    {
        var application = typeof(ICommand).Assembly;
        var domain = typeof(ContratoAcceso).Assembly;
        // Los mismos ensamblados que LlamadaAlAlcanceDeCarteraEnEscrituraTests, más Domain, donde están las escrituras: una
        // llamada por interfaz con su implementación en Infrastructure o Web cuenta como la de su implementación.
        var grafo = new GrafoDeLlamadasIl(
        [
            application,
            domain,
            typeof(CaeManager.Infrastructure.Persistence.CaeManagerDbContext).Assembly,
            ReflexionArquitecturaHelper.CargarAssembly("CaeManager.Web"),
        ]);

        var escrituras = EscriturasDeEmpresaContratista(domain);
        var alcanzanEscritura = grafo.QueAlcanzan(escrituras);

        var alcance = application.GetType(NombreAlcance, throwOnError: true)!;
        var ids = MetodosDe(alcance, "IdsElegiblesAsync");
        var decision = MetodosDe(alcance, "Elegibles", "Acotar", "EsElegibleAsync");
        var alcanzanIds = grafo.QueAlcanzan(ids);
        var alcanzanDecision = grafo.QueAlcanzan(decision);

        var handlers = new Dictionary<string, HandlerMedido>(StringComparer.Ordinal);
        var pasaPorElAlcance = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var grupo in ReflexionArquitecturaHelper.TiposDe(application)
                     .Where(t => t is { IsClass: true, IsAbstract: false })
                     .SelectMany(t => t.GetInterfaces()
                         .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequestHandler<,>)
                                     && typeof(ICommandBase).IsAssignableFrom(i.GetGenericArguments()[0]))
                         .Select(i => (Handler: t, Interfaz: i)))
                     .GroupBy(h => h.Handler))
        {
            var varios = grupo.Count() > 1;
            foreach (var (handler, interfaz) in grupo)
            {
                var handle = (MethodInfo)handler.GetInterfaceMap(interfaz).TargetMethods
                    .Single(m => m.Name.EndsWith("Handle", StringComparison.Ordinal));
                var clave = ClaveMetodo.De(handle);
                // La clave es el espacio de nombres bajo Application más el handler (y la petición si atiende varias):
                // estable y única, sin depender del orden de GetTypes.
                var nombre = $"{handler.Namespace?.Replace("CaeManager.Application.", string.Empty, StringComparison.Ordinal)}.{handler.Name}"
                             + (varios ? $"[{interfaz.GetGenericArguments()[0].Name}]" : string.Empty);
                var pasa = alcanzanIds.Contains(clave) && alcanzanDecision.Contains(clave);
                pasaPorElAlcance[nombre] = pasa;
                if (!alcanzanEscritura.Contains(clave))
                    continue;

                if (!handlers.TryAdd(nombre, new HandlerMedido(pasa, grafo.Camino(handle, escrituras, alcanzanEscritura))))
                    throw new InvalidOperationException($"Dos handlers de escritura se llaman {nombre}");
            }
        }

        var irresolubles = grafo.Irresolubles.Select(i => $"{i.Modulo.Assembly.GetName().Name}: {i.Detalle}").ToList();

        return new Medida(escrituras, handlers, pasaPorElAlcance, irresolubles);
    }

    /// <summary>
    /// Los métodos que fijan qué Empresa es la Empresa contratista, todos del agregado del contrato de acceso salvo el último:
    /// <list type="bullet">
    /// <item>el setter de cualquier propiedad <c>EmpresaContratistaId</c> (lo alcanza todo método que la asigne, tenga el
    /// parámetro que tenga: el alta del contrato y, cuando llegue, la participación de otra Empresa contratista);</item>
    /// <item>los métodos y constructores con un parámetro <see cref="Guid"/> cuyo nombre contiene «empresa» y no «empresarial»
    /// (el Cliente empresarial no es la Empresa contratista), por si una Empresa llega sin pasar por ese setter;</item>
    /// <item>el alta de una Empresa contraparte (<see cref="Empresa.CrearComoContraparte"/>).</item>
    /// </list>
    /// El registro de accesos copia la Empresa contratista del contrato (no la elige) y vive en otro espacio de nombres, así que
    /// no entra; tampoco vincular el Tenant de la Empresa contratista, que no cambia de Empresa.
    /// </summary>
    private static IReadOnlyCollection<MethodBase> EscriturasDeEmpresaContratista(Assembly domain)
    {
        const BindingFlags Todos = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
                                   | BindingFlags.DeclaredOnly;
        var tiposDelContrato = ReflexionArquitecturaHelper.TiposDe(domain)
            .Where(t => t.Namespace == typeof(ContratoAcceso).Namespace)
            .ToList();

        var setters = tiposDelContrato
            .Select(t => t.GetProperty("EmpresaContratistaId", Todos)?.SetMethod)
            .OfType<MethodBase>();
        var conParametroEmpresa = tiposDelContrato
            .SelectMany(t => t.GetMethods(Todos).Cast<MethodBase>().Concat(t.GetConstructors(Todos)))
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(Guid)
                && p.Name is { } nombre
                && nombre.Contains("empresa", StringComparison.OrdinalIgnoreCase)
                && !nombre.Contains("empresarial", StringComparison.OrdinalIgnoreCase)));

        return [.. setters.Concat(conParametroEmpresa).Distinct(), typeof(Empresa).GetMethod(nameof(Empresa.CrearComoContraparte))!];
    }

    private static IReadOnlyCollection<MethodBase> MetodosDe(Type tipo, params string[] nombres)
    {
        var metodos = tipo.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => nombres.Contains(m.Name))
            .ToList<MethodBase>();
        metodos.Select(m => m.Name).Distinct().Should().BeEquivalentTo(nombres,
            $"{tipo.Name} tiene que seguir exponiendo {string.Join(", ", nombres)}; si cambian de nombre, cambia este trinquete");
        return metodos;
    }
}
