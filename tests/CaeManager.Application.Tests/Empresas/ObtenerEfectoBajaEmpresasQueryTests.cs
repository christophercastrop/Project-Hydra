using CaeManager.Application.Empresas;
using CaeManager.Application.Empresas.Queries.ObtenerEfectoBajaEmpresas;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Empresas;

public class ObtenerEfectoBajaEmpresasQueryTests
{
    private static readonly DateOnly Inicio = new(2026, 11, 2);
    private readonly Guid _empresa = Guid.NewGuid();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly Contratos _contratos = new();

    private Centro NuevoCentro(string nombre, Guid? contratista = null)
    {
        var centro = new Centro(Guid.NewGuid(), contratista ?? _empresa, nombre);
        _centros.ListaCentros.Add(centro);
        return centro;
    }

    private Task<EfectoBajaEmpresasDto> LeerAsync(AlcanceDatosServiceFalso alcance, params Guid[] ids) =>
        new ObtenerEfectoBajaEmpresasQueryHandler(_contratos, _centros, alcance).Handle(new(ids), default);

    [Fact]
    public async Task Nombra_los_contratos_y_los_Centros_sin_repetir_el_que_ya_sale_por_su_contrato()
    {
        var norte = NuevoCentro("Nave norte");
        NuevoCentro("Oficina");
        NuevoCentro("Ajeno", Guid.NewGuid());
        _contratos.Lista.Add(new(Guid.NewGuid(), norte.Id, norte.Nombre, "Mantenimiento", Inicio, false));

        var efecto = await LeerAsync(new AlcanceDatosServiceFalso(), _empresa, _empresa);

        efecto.ContratosDeAcceso.Should().Equal(new ContratoAfectadoDto("Nave norte", "Mantenimiento", Inicio));
        efecto.Centros.Should().Equal("Oficina");
        (efecto.HayMasContratos, efecto.HayMasCentros).Should().Be((false, false));
        _contratos.Pedidas.Should().Equal(_empresa);
    }

    [Fact]
    public async Task De_un_Centro_fuera_de_la_cartera_solo_dice_que_hay_mas()
    {
        var visible = NuevoCentro("Nave norte");
        NuevoCentro("Nave reservada");
        _contratos.HayOcultos = true;

        var efecto = await LeerAsync(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, empresaIdsVisibles: [_empresa], centroIdsVisibles: [visible.Id]), _empresa);

        efecto.ContratosDeAcceso.Should().BeEmpty();
        efecto.Centros.Should().Equal("Nave norte");
        (efecto.HayMasContratos, efecto.HayMasCentros).Should().Be((true, true));
    }

    [Fact]
    public async Task De_una_Empresa_fuera_de_la_cartera_no_dice_nada()
    {
        var centro = NuevoCentro("Nave norte");
        _contratos.Lista.Add(new(Guid.NewGuid(), centro.Id, centro.Nombre, null, Inicio, false));

        var efecto = await LeerAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [centro.Id]), _empresa);

        efecto.Should().BeEquivalentTo(new EfectoBajaEmpresasDto([], [], false, false));
        _contratos.Pedidas.Should().BeNull("ni se pregunta por ella");
    }

    [Fact]
    public void El_acceso_de_un_contrato_depende_de_las_Empresas_con_participacion_activa()
    {
        var hoy = DateTime.UtcNow;
        var dia = Domain.Common.DiaDeNegocio.De(hoy);
        var otra = Guid.NewGuid();
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), _empresa, dia.AddDays(-10), null, null);
        contrato.AnadirParticipacion(otra, dia.AddDays(-5));
        bool Depende(params Guid[] ids) => ContratoVinculadoSinFinalizar.QueDependenDeLasEmpresas(ids, dia).Compile()(contrato);

        Depende(_empresa).Should().BeTrue();
        Depende(Guid.NewGuid(), otra).Should().BeTrue();
        Depende(Guid.NewGuid()).Should().BeFalse();

        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!.SetValue(contrato, dia.AddDays(1));
        Depende(_empresa).Should().BeTrue("un Activo con el cierre por llegar da acceso hasta ese día");
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!.SetValue(contrato, dia);
        Depende(_empresa).Should().BeFalse("la consulta excluye los contratos con cierre real hoy");
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!.SetValue(contrato, null);

        contrato.RetirarParticipacion(_empresa, dia, Guid.NewGuid(), hoy);
        Depende(_empresa).Should().BeFalse("ya salió del contrato");

        contrato.Finalizar(dia);
        Depende(otra).Should().BeFalse();
    }

    private sealed class Contratos : IContratosDeAccesoDeEmpresa
    {
        public List<ContratoDeAccesoDeEmpresa> Lista { get; } = [];
        public IReadOnlyCollection<Guid>? Pedidas { get; private set; }

        public bool HayOcultos { get; set; }

        public Task<ContratosDeAccesoDeEmpresas> ListarSinTerminarAsync(
            IReadOnlyCollection<Guid> empresaIds, CancellationToken cancellationToken = default)
        {
            Pedidas = empresaIds;
            return Task.FromResult(new ContratosDeAccesoDeEmpresas(Lista, HayOcultos));
        }
    }
}
