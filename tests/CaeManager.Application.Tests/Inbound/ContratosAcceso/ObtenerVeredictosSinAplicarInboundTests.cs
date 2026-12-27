using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary><see cref="ObtenerVeredictosSinAplicarInboundQuery"/>, con los dobles de <see cref="EvidenciasInboundTests"/>.</summary>
public partial class EvidenciasInboundTests
{
    private Task<VeredictosSinAplicarInboundDto> SinAplicarAsync(Guid? clienteVisible = null, ActorAuditoria? actor = null, bool nombresVisibles = true,
        string rol = "GestorCae", int tramos = 1, IAlcanceDatosService? alcance = null) =>
        new ObtenerVeredictosSinAplicarInboundQueryHandler(new AutorizacionInboundQuePermite(), _contratos, alcance ?? Alcance(clienteVisible ?? _cliente),
                new UsuarioFijo(_gestor, rol), new ActorFijo(actor ?? SinImpersonacion), new VeredictosQueryContextFalso(_veredictos.Lista), _tipos, _centros,
                new DirectorioUsuariosServiceFalso(nombresVisibles), new RelojFijo(Ahora))
            .Handle(new(tramos), CancellationToken.None);

    [Fact]
    public async Task Las_decisiones_que_se_pueden_intentar_cerrar_salen_de_la_mas_antigua_a_la_mas_nueva()
    {
        var reciente = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        var antigua = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera + TimeSpan.FromHours(5), Ilegible);
        VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera - TimeSpan.FromSeconds(1));

        var leidas = await SinAplicarAsync();

        leidas.Total.Should().Be(2);
        leidas.Veredictos.Select(v => (v.Id, v.Tipo)).Should().Equal(
            (antigua.Id, TipoVeredictoInbound.Rechazado), (reciente.Id, TipoVeredictoInbound.Validado));
        leidas.Veredictos[1].Should().BeEquivalentTo(new
        {
            Centro = _centro.Nombre,
            TipoDocumento = _tipoFormacion.Nombre,
            RegistradoPor = $"Usuario {_gestor:N}"[..12],
            reciente.RegistradoEnUtc
        });
    }

    [Fact]
    public async Task Una_decision_ya_resuelta_no_sale_como_sin_aplicar()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        (await SinAplicarAsync()).Total.Should().Be(1);

        (await Cerrar().Handle(new(veredicto.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();

        (await SinAplicarAsync()).Veredictos.Should().BeEmpty();
    }

    [Fact]
    public async Task Las_decisiones_sin_aplicar_son_solo_las_de_la_cartera_de_quien_valida_y_nunca_bajo_impersonacion()
    {
        VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);

        (await SinAplicarAsync(clienteVisible: Guid.NewGuid())).Should().BeEquivalentTo(new VeredictosSinAplicarInboundDto([], 0));
        (await SinAplicarAsync(rol: "Consulta")).Should().BeEquivalentTo(new VeredictosSinAplicarInboundDto([], 0));
        (await SinAplicarAsync(actor: ConImpersonacion)).Should().BeEquivalentTo(new VeredictosSinAplicarInboundDto([], 0));
    }

    [Fact]
    public async Task Cada_lectura_de_las_decisiones_sin_aplicar_usa_la_cartera_de_ese_momento()
    {
        VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        var alcance = new AlcanceMemoizadoRevocableFalso(Alcance(_cliente));
        (await SinAplicarAsync(alcance: alcance)).Total.Should().Be(1);

        alcance.Revocar();

        (await SinAplicarAsync(tramos: 2, alcance: alcance)).Should().BeEquivalentTo(new VeredictosSinAplicarInboundDto([], 0));
    }

    [Fact]
    public async Task El_total_de_decisiones_sin_aplicar_cuenta_las_de_la_cartera_que_no_caben()
    {
        var otroCliente = Guid.NewGuid();
        var otroCentro = new Centro(otroCliente, otroCliente, nombre: "Otro Centro", codigoCentro: "OTR", direccion: "Calle de prueba, 1",
            contacto: null, contratoVigenteHasta: null);
        _centros.ListaCentros.Add(otroCentro);
        var ajeno = ContratoAcceso.Crear(otroCliente, otroCentro.Id, _empresas.ListaEmpresas[0].Id, new DateOnly(2026, 3, 1), null, null);
        _contratos.ListaContratos.Add(ajeno);
        for (var i = 0; i <= ObtenerVeredictosSinAplicarInboundQuery.Tramo; i++)
            VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera + TimeSpan.FromMinutes(i));
        _veredictos.Lista.Add(VeredictoInbound.Validar(
            new(ajeno.Id, _tenantContratista, Guid.NewGuid(), HuellaDelContenido, _tipoFormacion.Id, FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento),
            ViaVeredictoInbound.Manual, _gestor, Ahora.UtcDateTime.AddDays(-30)));

        var leidas = await SinAplicarAsync();

        leidas.Veredictos.Should().HaveCount(ObtenerVeredictosSinAplicarInboundQuery.Tramo).And.NotContain(v => v.Centro == otroCentro.Nombre);
        leidas.Total.Should().Be(ObtenerVeredictosSinAplicarInboundQuery.Tramo + 1);
    }

    [Theory]
    [InlineData(int.MinValue, ObtenerVeredictosSinAplicarInboundQuery.Tramo)]
    [InlineData(2, 2 * ObtenerVeredictosSinAplicarInboundQuery.Tramo)]
    [InlineData(int.MaxValue, ObtenerVeredictosSinAplicarInboundQuery.MaximoTramos * ObtenerVeredictosSinAplicarInboundQuery.Tramo)]
    public async Task Las_decisiones_sin_aplicar_se_amplian_por_tramos_con_un_tope(int tramos, int esperadas)
    {
        var total = ObtenerVeredictosSinAplicarInboundQuery.MaximoTramos * ObtenerVeredictosSinAplicarInboundQuery.Tramo + 1;
        for (var i = 0; i < total; i++)
            VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera + TimeSpan.FromMinutes(i));

        var leidas = await SinAplicarAsync(tramos: tramos);

        leidas.Veredictos.Should().HaveCount(esperadas).And.BeInAscendingOrder(v => v.RegistradoEnUtc);
        leidas.Total.Should().Be(total);
    }

    [Fact]
    public async Task Una_decision_sin_aplicar_de_un_Centro_eliminado_sale_sin_su_nombre()
    {
        VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        _centros.ListaCentros.Clear();

        var leidas = await SinAplicarAsync();

        leidas.Total.Should().Be(1);
        leidas.Veredictos.Should().ContainSingle().Which.Centro.Should().BeNull();
    }

    [Fact]
    public async Task Una_decision_sin_aplicar_de_una_cuenta_que_ya_no_se_ve_sale_sin_nombre()
    {
        VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);

        (await SinAplicarAsync(nombresVisibles: false)).Veredictos.Should().ContainSingle().Which.RegistradoPor.Should().BeNull();
    }
}
