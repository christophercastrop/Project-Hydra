using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Notificaciones.Queries.ObtenerNotificacionesPendientes;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Notificaciones;
using FluentAssertions;

namespace CaeManager.Application.Tests.Notificaciones;

/// <summary>Un aviso que enlaza una conversación solo se lee mientras la persona la ve; los demás no cambian.</summary>
public class AvisosDeConversacionVisiblesTests
{
    private readonly Guid _persona = Guid.NewGuid();
    private readonly Guid _clienteEmpresarial = Guid.NewGuid();
    private readonly NotificacionUsuarioRepositorioFalso _repositorio = new();
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();

    [Fact]
    public async Task Quien_pierde_la_cartera_deja_de_leer_el_aviso_que_ya_tenia_y_conserva_los_demas()
    {
        var conversacion = new Conversacion("Requerimiento", _clienteEmpresarial);
        _comunicaciones.ListaConversaciones.Add(conversacion);
        var critico = Avisar(EnlaceAConversacion.Para(conversacion.Id));
        var otro = Avisar("/bandeja");
        var sinEnlace = Avisar(null);

        (await LeerAsync(ConCartera())).Should().Equal([critico, otro, sinEnlace], "control: con cartera lo lee");
        (await LeerAsync(SinCartera())).Should().Equal([otro, sinEnlace]);

        _repositorio.Notificaciones.Should().HaveCount(3).And.OnlyContain(n => !n.Leida, "ocultarlo no lo borra ni lo marca");
        (await LeerAsync(ConCartera())).Should().Contain(critico, "si recupera la cartera, vuelve a leerlo");
        _comunicaciones.ConsultasFueraDeInstantanea.Should().Be(0);
    }

    [Fact]
    public async Task Un_enlace_que_no_se_puede_interpretar_o_a_una_conversacion_que_no_existe_no_se_lee()
    {
        Avisar("/comunicaciones?conversacion=otra-cosa");
        Avisar(EnlaceAConversacion.Para(Guid.NewGuid()));
        (await LeerAsync(ConCartera())).Should().BeEmpty();
    }

    [Fact]
    public async Task La_Direccion_CAE_lee_todo_aviso_critico()
    {
        var critico = Avisar(EnlaceAConversacion.Para(Guid.NewGuid()));
        (await LeerAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true), "DireccionCae")).Should().Equal([critico]);
    }

    /// <summary>El aviso enlaza un hilo que la bandeja no le enseña: tener acceso total no lo convierte en Dirección CAE.</summary>
    [Theory]
    [InlineData("Administrador")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Otro_perfil_con_acceso_total_solo_lee_el_aviso_de_una_conversacion_que_ve(string? rol)
    {
        var conversacion = new Conversacion("Requerimiento", _clienteEmpresarial);
        _comunicaciones.ListaConversaciones.Add(conversacion);
        var visible = Avisar(EnlaceAConversacion.Para(conversacion.Id));
        Avisar(EnlaceAConversacion.Para(Guid.NewGuid()));
        (await LeerAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true), rol)).Should().Equal([visible]);
    }

    [Fact]
    public async Task La_Direccion_CAE_sin_acceso_total_sigue_la_regla_de_la_bandeja()
    {
        Avisar(EnlaceAConversacion.Para(Guid.NewGuid()));
        (await LeerAsync(SinCartera(), "DireccionCae")).Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_avisos_de_conversacion_no_se_abre_ninguna_instantanea()
    {
        var otro = Avisar("/comunicaciones");
        (await LeerAsync(SinCartera())).Should().Equal([otro]);
        _comunicaciones.InstantaneasAbiertas.Should().Be(0);
    }

    private AlcanceDatosServiceFalso ConCartera() => new(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial]);

    private static AlcanceDatosServiceFalso SinCartera() => new(tieneAccesoTotal: false);

    private Guid Avisar(string? enlace)
    {
        var aviso = new NotificacionUsuario(_persona, "Aviso", "Mensaje", enlace, "Abrir");
        _repositorio.Agregar(aviso);
        return aviso.Id;
    }

    private async Task<List<Guid>> LeerAsync(IAlcanceDatosService alcance, string? rol = "CoordinadorCae")
    {
        var sesion = new CurrentUserServiceFalso(_persona, rol);
        var visibles = new AvisosVisibles(LecturaConVisibilidadPruebas.Sobre(_comunicaciones), _comunicaciones, alcance, sesion,
            new IntegracionesQueryContextFalso(), new Tenant());
        var avisos = await new ObtenerNotificacionesPendientesQueryHandler(_repositorio, sesion, visibles)
            .Handle(new ObtenerNotificacionesPendientesQuery(), CancellationToken.None);
        return avisos.Select(a => a.Id).ToList();
    }

    private sealed class Tenant : ITenantActual
    {
        public Guid? TenantId { get; } = Guid.NewGuid();
    }
}
