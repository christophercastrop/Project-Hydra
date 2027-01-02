using CaeManager.Application.DerechosInteresado;
using CaeManager.Application.Common;
using CaeManager.Application.Notificaciones.Queries.ObtenerAvisosCampana;
using CaeManager.Application.Notificaciones.Queries.ObtenerNotificacionesPendientes;
using CaeManager.Application.Operaciones.ApoyoCartera.Queries;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios.Queries.ObtenerOperacionesSinPrincipal;
using CaeManager.Domain.Common;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Notificaciones;

/// <summary>
/// <see cref="ObtenerAvisosCampanaQuery"/> agrupa en un despacho las cuatro fuentes del Núcleo de la campana de avisos.
/// Lo que aquí se demuestra es que la agrupación es transparente —envía las mismas Queries, con los mismos argumentos y
/// en el mismo orden, y devuelve sus respuestas sin tocarlas— y que las cuatro comparten una sola operación de la
/// puerta de acceso a datos. El filtrado por Tenant, alcance y cartera es de cada Query enviada y lo prueban sus propios
/// tests: aquí lo deciden los handlers falsos.
/// </summary>
public class ObtenerAvisosCampanaQueryTests
{
    private static readonly Guid TenantPropio = Guid.NewGuid();

    public static TheoryData<string> Actores => new()
    {
        "Gestor CAE con cartera", "Gestor CAE sin cartera", "Coordinador CAE", "Usuario de otro Tenant",
    };

    private static SolicitudIncorporacionCarteraDto Solicitud(bool puedeResolver) => new(
        Guid.NewGuid(), TenantPropio, "Empresa A", Guid.NewGuid(), "Solicitante", "Mensaje", default, DateTime.UtcNow,
        ResueltaEnUtc: null, NombreResolutor: null, PuedeResolver: puedeResolver, PuedeRevocar: false);

    /// <summary>Lo que cada Query enviada responde a cada actor; el falso no filtra nada más.</summary>
    private static Dictionary<Type, object> RespuestasDe(string actor) => actor switch
    {
        // Un Gestor CAE ve sus propias solicitudes en la bandeja, pero la campana no se las ofrece: no las resuelve él.
        "Gestor CAE con cartera" => new()
        {
            [typeof(ObtenerNotificacionesPendientesQuery)] = (IReadOnlyList<NotificacionDto>)[new(Guid.NewGuid(), "Aviso", "Mensaje", "/empresas", "Abrir")],
            [typeof(ObtenerSolicitudesIncorporacionCarteraQuery)] = Result.Exito(new BandejaIncorporacionCarteraDto(false, [Solicitud(true)], [], [])),
            [typeof(ObtenerPropuestasApoyoPendientesQuery)] = new PropuestasApoyoPendientesDto(
                [new(Guid.NewGuid(), TenantPropio, "Empresa A", Guid.NewGuid(), Guid.NewGuid(), "Proponente", Guid.NewGuid(), "Gestora", DateTime.UtcNow)], []),
            [typeof(ObtenerOperacionesSinPrincipalQuery)] = AlertaDePrincipal.Ninguna,
        },
        "Gestor CAE sin cartera" => new()
        {
            [typeof(ObtenerNotificacionesPendientesQuery)] = (IReadOnlyList<NotificacionDto>)[],
            [typeof(ObtenerSolicitudesIncorporacionCarteraQuery)] = Result.Exito(new BandejaIncorporacionCarteraDto(false, [], [], [])),
            [typeof(ObtenerPropuestasApoyoPendientesQuery)] = PropuestasApoyoPendientesDto.Vacia,
            [typeof(ObtenerOperacionesSinPrincipalQuery)] = AlertaDePrincipal.Ninguna,
        },
        "Coordinador CAE" => new()
        {
            [typeof(ObtenerNotificacionesPendientesQuery)] = (IReadOnlyList<NotificacionDto>)[],
            [typeof(ObtenerSolicitudesIncorporacionCarteraQuery)] = Result.Exito(new BandejaIncorporacionCarteraDto(
                true, [Solicitud(true), Solicitud(false)], [], [])),
            [typeof(ObtenerPropuestasApoyoPendientesQuery)] = PropuestasApoyoPendientesDto.Vacia,
            [typeof(ObtenerOperacionesSinPrincipalQuery)] = AlertaDePrincipal.Ninguna,
        },
        // Quien no es del Operador CAE: la bandeja le responde con fallo y el resto, vacío. La agrupación no lo convierte en éxito.
        _ => new()
        {
            [typeof(ObtenerNotificacionesPendientesQuery)] = (IReadOnlyList<NotificacionDto>)[],
            [typeof(ObtenerSolicitudesIncorporacionCarteraQuery)] = Result.Fallo<BandejaIncorporacionCarteraDto>(ErroresEncargoAdministracion.ActoExcluido),
            [typeof(ObtenerPropuestasApoyoPendientesQuery)] = PropuestasApoyoPendientesDto.Vacia,
            [typeof(ObtenerOperacionesSinPrincipalQuery)] = AlertaDePrincipal.Ninguna,
        },
    };

    [Theory]
    [MemberData(nameof(Actores))]
    public async Task Devuelve_lo_mismo_que_las_cuatro_Queries_enviadas_por_separado(string actor)
    {
        var mediador = new MediadorConPuerta(RespuestasDe(actor));

        var separadas = new object[]
        {
            await mediador.Send(new ObtenerNotificacionesPendientesQuery()),
            await mediador.Send(new ObtenerSolicitudesIncorporacionCarteraQuery(SoloPendientes: true)),
            await mediador.Send(new ObtenerPropuestasApoyoPendientesQuery()),
            await mediador.Send(new ObtenerOperacionesSinPrincipalQuery()),
        };
        var enviadasPorSeparado = mediador.Enviadas.ToList();
        mediador.Enviadas.Clear();

        var agrupada = await mediador.Send(new ObtenerAvisosCampanaQuery());

        // Mismas Queries, con los mismos argumentos (igualdad de record: SoloPendientes incluido) y en el mismo orden.
        var esperadas = new List<object> { new ObtenerAvisosCampanaQuery() };
        esperadas.AddRange(enviadasPorSeparado);
        mediador.Enviadas.Should().Equal(esperadas);
        // Mismas respuestas: las mismas instancias, sin copiar, filtrar ni completar nada.
        ((object)agrupada.Notificaciones).Should().BeSameAs(separadas[0]);
        agrupada.Propuestas.Should().BeSameAs(separadas[2]);
        agrupada.SinPrincipal.Should().BeSameAs(separadas[3]);
        agrupada.PlazosDerechos.Should().Be(new AvisosPlazoDerechos(1, 2, 3));
        // Las solicitudes, con el mismo criterio que la campana aplicaba sobre la respuesta suelta (copiado tal cual).
        var solicitudes = (Result<BandejaIncorporacionCarteraDto>)separadas[1];
        var loQueMostrabaLaCampana = solicitudes.EsExitoso && solicitudes.Valor.EsCoordinadorCae
            ? solicitudes.Valor.Pendientes.Where(s => s.PuedeResolver).ToList()
            : [];
        agrupada.Solicitudes.Should().Equal(loQueMostrabaLaCampana);
    }

    [Fact]
    public async Task Un_Coordinador_CAE_recibe_solo_las_solicitudes_que_puede_resolver()
    {
        var mediador = new MediadorConPuerta(RespuestasDe("Coordinador CAE"));

        var agrupada = await mediador.Send(new ObtenerAvisosCampanaQuery());

        // Control de la Theory: sin este, una proyección que lo dejara todo vacío pasaría la equivalencia en los demás actores.
        agrupada.Solicitudes.Should().ContainSingle().Which.PuedeResolver.Should().BeTrue();
    }

    [Fact]
    public async Task Las_cuatro_fuentes_comparten_una_sola_operacion_de_la_puerta()
    {
        var mediador = new MediadorConPuerta(RespuestasDe("Gestor CAE con cartera"));

        // Antes: cada Query, su operación de la puerta y su apertura de conexión con el contexto RLS firmado.
        await mediador.Send(new ObtenerNotificacionesPendientesQuery());
        await mediador.Send(new ObtenerSolicitudesIncorporacionCarteraQuery(SoloPendientes: true));
        await mediador.Send(new ObtenerPropuestasApoyoPendientesQuery());
        await mediador.Send(new ObtenerOperacionesSinPrincipalQuery());
        mediador.Aperturas.Should().Be(4, "control del instrumento: por separado, cada Query abre la suya");

        mediador.Aperturas = 0;
        await mediador.Send(new ObtenerAvisosCampanaQuery());

        mediador.Aperturas.Should().Be(1, "los envíos anidados reentran en la puerta del despacho agrupado y reutilizan su conexión");
    }

    [Fact]
    public async Task Cancelar_la_lectura_de_plazos_cancela_la_campana()
    {
        var mediador = new MediadorConPuerta(RespuestasDe("Gestor CAE con cartera")) { CancelarPlazos = true };

        var carga = () => mediador.Send(new ObtenerAvisosCampanaQuery());

        await carga.Should().ThrowAsync<OperationCanceledException>();
        mediador.LecturasDerechos.Should().Be(1);
    }

    [Fact]
    public async Task Si_el_circuito_se_cierra_tras_la_ultima_consulta_no_se_leen_los_plazos_de_derechos()
    {
        var mediador = new MediadorConPuerta(RespuestasDe("Gestor CAE con cartera"));
        mediador.AlResponder = puerta =>
        {
            if (mediador.Enviadas.Last() is ObtenerOperacionesSinPrincipalQuery)
                _ = puerta.CerrarAsync(TimeSpan.Zero);
        };

        var carga = () => mediador.Send(new ObtenerAvisosCampanaQuery());

        await carga.Should().ThrowAsync<OperationCanceledException>();
        mediador.LecturasDerechos.Should().Be(0);
    }

    [Fact]
    public async Task Si_la_puerta_se_cierra_a_media_carga_no_se_envia_ninguna_fuente_mas()
    {
        var mediador = new MediadorConPuerta(RespuestasDe("Gestor CAE con cartera"));
        // El circuito se cierra mientras responde la primera fuente: la puerta queda cerrada a mitad del despacho.
        mediador.AlResponder = puerta => { mediador.AlResponder = null; _ = puerta.CerrarAsync(TimeSpan.Zero); };

        var carga = () => mediador.Send(new ObtenerAvisosCampanaQuery());

        await carga.Should().ThrowAsync<OperationCanceledException>();
        mediador.Enviadas.Should().HaveCount(2, "la agrupada y la primera fuente; las otras tres no llegan a enviarse con la puerta cerrada");
    }

    /// <summary>
    /// Un mediador mínimo con el behavior de serialización real y una <see cref="PuertaAccesoDatos"/> real. Cada
    /// handler falso retiene una «conexión» como lo hace <c>TenantRlsConnectionInterceptor</c>
    /// (<see cref="PuertaAccesoDatos.RetenerHastaSalir"/>): una apertura por operación de la puerta.
    /// </summary>
    private sealed class MediadorConPuerta(Dictionary<Type, object> respuestas) : ISender, IAlertasPlazoDerechos
    {
        public int LecturasDerechos { get; private set; }
        public bool CancelarPlazos { get; init; }
        public Task<AvisosPlazoDerechos> LeerAsync(CancellationToken cancellationToken)
        {
            LecturasDerechos++;
            if (CancelarPlazos) throw new OperationCanceledException(cancellationToken);
            return Task.FromResult(new AvisosPlazoDerechos(1, 2, 3));
        }

        private readonly PuertaAccesoDatos _puerta = new();
        private readonly object _conexion = new();

        public List<object> Enviadas { get; } = [];
        public int Aperturas { get; set; }
        public Action<PuertaAccesoDatos>? AlResponder { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            return new SerializacionAccesoDatosBehavior<IRequest<TResponse>, TResponse>(_puerta)
                .Handle(request, _ => ResponderAsync(request, cancellationToken), cancellationToken);
        }

        private Task<TResponse> ResponderAsync<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken)
        {
            if (request is ObtenerAvisosCampanaQuery agrupada)
                return (Task<TResponse>)(object)new ObtenerAvisosCampanaQueryHandler(
                    this, _puerta, this, NullLogger<ObtenerAvisosCampanaQueryHandler>.Instance).Handle(agrupada, cancellationToken);

            _puerta.RetenerHastaSalir(_conexion, () => Aperturas++, () => ValueTask.CompletedTask);
            AlResponder?.Invoke(_puerta);
            return Task.FromResult((TResponse)respuestas[request.GetType()]);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
