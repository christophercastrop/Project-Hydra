using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;
using MediatR;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// MJ-08 (plan de mejora del código, 2026-10-31): <b>todo <c>IRequest</c> de Application es un Command o una Query</b>,
/// salvo la lista congelada.
///
/// <para>
/// <b>Por qué.</b> <see cref="AutorizacionEscrituraBehavior{TRequest,TResponse}"/> autoriza por la interfaz marcador
/// <see cref="ICommandBase"/>. <c>ArquitecturaCommandsTests</c> (Application.Tests) cierra las dos direcciones del
/// nombre (<c>*Command</c> ⇔ <c>ICommand</c>), pero no ve un <c>IRequest</c> que no se llame ni <c>*Command</c> ni
/// <c>*Query</c>: si su handler escribe, ningún behavior de escritura lo autoriza y ningún test lo nota. Este test
/// enumera por reflexión todos los <c>IBaseRequest</c> concretos del ensamblado que no son <see cref="ICommandBase"/>
/// ni se llaman <c>*Query</c>, y exige que el conjunto sea exactamente el de <c>Congelados/Requests-sin-ICommand-ni-Query.txt</c>.
/// Un request nuevo de esa clase es una línea que falta (<c>NUEVA</c>): hay que hacerlo <c>ICommand</c> o <c>*Query</c>, o
/// justificarlo en la lista; uno que se migre baja la lista (<c>OBSOLETA</c>).
/// </para>
///
/// <para>
/// Todo <c>Handle</c> que alcanza <c>IUnitOfWork.SaveChangesAsync</c> en el IL de Application debe pasar por la
/// autorización de escritura. Queda fuera la persistencia por otros puertos, como la renovación de credenciales
/// de <c>AccesoGraphService.ObtenerAccessTokenVigenteYGuardarAsync</c>.
/// <c>IStreamRequest&lt;&gt;</c> no es <c>IBaseRequest</c> y no se escanea. Tampoco se mide que el
/// <c>ICommand</c> haga además su propia comprobación de alcance (eso es de <c>AlcanceDeCarteraEnEscrituraTests</c> y
/// afines). Una <c>INotification</c> con handler que escriba no pasa por este pipeline.
/// </para>
/// </summary>
public class RequestsSinAutorizacionDeEscrituraCongeladosTests
{
    private const string Lista = "Requests-sin-ICommand-ni-Query";

    private const string Guia =
        "Un IRequest que no es Command ni Query se salta AutorizacionEscrituraBehavior: si su handler escribe, " +
        "cualquier rol podría ejecutarlo. NUEVA: hazlo ICommand (sufijo Command) si escribe, o *Query si solo lee; solo si " +
        "es de verdad otra cosa, añade la línea a tests/CaeManager.Architecture.Tests/Congelados/" + Lista + ".txt con un " +
        "comentario '#' que diga por qué. OBSOLETA: lo has migrado; borra la línea.";

    private static readonly Assembly Application = typeof(ICommandBase).Assembly;

    [Fact]
    public void Toda_peticion_que_guarda_cambios_pasa_por_la_autorizacion_de_escritura()
    {
        var escrituras = Escrituras(Application.GetTypes(), new GrafoDeLlamadasIl([Application]));
        escrituras.Should().NotBeEmpty("hay comandos reales que persisten cambios");
        SinAutorizacion(escrituras).Should().BeEmpty(
            "AutorizacionEscrituraBehavior solo autoriza peticiones que implementan ICommandBase");
    }

    [Fact]
    public void Solo_se_senala_la_Query_que_guarda_aunque_comparta_clase_con_otra()
    {
        var grafo = new GrafoDeLlamadasIl([Application, typeof(Consultas).Assembly]);
        var escrituras = Escrituras([typeof(Consultas)], grafo);
        SinAutorizacion(escrituras).Should().Equal(typeof(ConsultaSinteticaQuery));

        var puerto = typeof(IPersistencia).GetMethod(nameof(IPersistencia.ProcesarAsync))!;
        grafo.QueAlcanzan([Guardar]).Should().NotContain(ClaveMetodo.De(puerto),
            "la otra implementación solo lee y las pruebas de guardas siguen exigiendo todas las implementaciones");
    }

    private static readonly MethodInfo Guardar = typeof(IUnitOfWork).GetMethod(nameof(IUnitOfWork.SaveChangesAsync))!;

    private static IEnumerable<Type> SinAutorizacion(IEnumerable<Type> escrituras) =>
        escrituras.Where(t => !typeof(ICommandBase).IsAssignableFrom(t));

    private static List<Type> Escrituras(IEnumerable<Type> tipos, GrafoDeLlamadasIl grafo)
    {
        grafo.Irresolubles.Should().BeEmpty("una referencia perdida puede ocultar una escritura");
        var guardan = grafo.QuePuedenAlcanzar([Guardar]);
        var escrituras = new List<Type>();
        foreach (var tipo in tipos.Where(t => !t.IsAbstract))
        {
            foreach (var contrato in tipo.GetInterfaces().Where(i => i.IsGenericType))
            {
                var definicion = contrato.GetGenericTypeDefinition();
                if (definicion != typeof(IRequestHandler<,>) && definicion != typeof(IRequestHandler<>))
                    continue;

                var handle = tipo.GetInterfaceMap(contrato).TargetMethods.Single();
                if (guardan.Contains(ClaveMetodo.De(handle)))
                    escrituras.Add(contrato.GetGenericArguments()[0]);
            }
        }

        return escrituras;
    }

    private sealed record SoloLecturaQuery : IRequest<int>;

    private interface IPersistencia
    {
        Task<int> ProcesarAsync(CancellationToken cancellationToken);
    }

    private sealed class ConCambios(IUnitOfWork unidad) : IPersistencia
    {
        public Task<int> ProcesarAsync(CancellationToken cancellationToken) => unidad.SaveChangesAsync(cancellationToken);
    }

    private sealed class SinCambios : IPersistencia
    {
        public Task<int> ProcesarAsync(CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private sealed class Consultas(IPersistencia puerto) :
        IRequestHandler<ConsultaSinteticaQuery, int>, IRequestHandler<SoloLecturaQuery, int>
    {
        public Task<int> Handle(SoloLecturaQuery request, CancellationToken cancellationToken) => Task.FromResult(1);

        public Task<int> Handle(ConsultaSinteticaQuery request, CancellationToken cancellationToken) =>
            GuardarAsync(cancellationToken);

        private Task<int> GuardarAsync(CancellationToken cancellationToken) => puerto.ProcesarAsync(cancellationToken);
    }

    [Fact]
    public void Todo_IRequest_de_Application_es_Command_o_Query_salvo_la_lista_congelada()
    {
        var fallo = ListaCongelada.Verificar(Lista, Medir(Application.GetTypes()), Guia);

        fallo.Should().BeNull();
    }

    [Fact]
    public void El_escaner_ve_los_Commands_y_las_Queries_de_Application()
    {
        // Control positivo independiente de la lista: si la reflexión no viera Commands y Queries, «ningún request
        // suelto» valdría por vacío.
        var requests = RequestsConcretos(Application.GetTypes()).ToList();

        requests.Count(t => typeof(ICommandBase).IsAssignableFrom(t)).Should().BeGreaterThan(100);
        requests.Count(t => t.Name.EndsWith("Query", StringComparison.Ordinal)).Should().BeGreaterThan(100);
    }

    [Fact]
    public void El_detector_separa_Commands_Queries_y_requests_sueltos()
    {
        // Tipos sintéticos: el detector se prueba con fuentes propias, nunca con una entrada de la lista.
        EsRequestSuelto(typeof(RequestSueltoSintetico)).Should().BeTrue();
        EsRequestSuelto(typeof(ConsultaSinteticaQuery)).Should().BeFalse();
        EsRequestSuelto(typeof(OrdenSinteticaCommand)).Should().BeFalse();
    }

    [Fact]
    public void Medir_devuelve_los_sueltos_incluidos_los_anidados_y_los_structs()
    {
        var medido = Medir([
            typeof(RequestSueltoSintetico),
            typeof(Contenedor.RequestAnidadoSintetico),
            typeof(RequestStructSintetico),
            typeof(ConsultaSinteticaQuery),
            typeof(OrdenSinteticaCommand),
            typeof(AbstractoSintetico),
        ]);

        var simbolos = medido.Keys.Select(u => u.Simbolo).ToList();

        simbolos.Should().HaveCount(3);
        simbolos.Should().Contain(x => x.EndsWith("+" + nameof(RequestSueltoSintetico), StringComparison.Ordinal));
        simbolos.Should().Contain(x => x.EndsWith("Contenedor+" + nameof(Contenedor.RequestAnidadoSintetico), StringComparison.Ordinal));
        simbolos.Should().Contain(x => x.EndsWith("+" + nameof(RequestStructSintetico), StringComparison.Ordinal));
    }

    internal static IReadOnlyDictionary<Ubicacion, int> Medir(IEnumerable<Type> tipos) =>
        RequestsConcretos(tipos)
            .Where(EsRequestSuelto)
            .ToDictionary(t => new Ubicacion(t.Namespace ?? "(sin espacio de nombres)", NombreLegible(t)), _ => 1);

    private static IEnumerable<Type> RequestsConcretos(IEnumerable<Type> tipos) =>
        tipos.Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IBaseRequest).IsAssignableFrom(t));

    private static bool EsRequestSuelto(Type t) =>
        !typeof(ICommandBase).IsAssignableFrom(t) && !t.Name.EndsWith("Query", StringComparison.Ordinal);

    private static string NombreLegible(Type t) => t.DeclaringType is { } padre ? $"{padre.Name}+{t.Name}" : t.Name;

    private sealed record RequestSueltoSintetico : IRequest<int>;

    private sealed record ConsultaSinteticaQuery : IRequest<int>;

    private readonly record struct RequestStructSintetico : IRequest<int>;

    private abstract record AbstractoSintetico : IRequest<int>;

    private static class Contenedor
    {
        internal sealed record RequestAnidadoSintetico : IRequest<int>;
    }

    private sealed record OrdenSinteticaCommand : ICommand;
}
