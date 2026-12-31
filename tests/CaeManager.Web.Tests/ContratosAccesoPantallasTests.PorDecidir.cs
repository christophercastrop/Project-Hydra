using Bunit;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>Aviso del listado cuando un contrato de acceso tiene asignaciones de Trabajadores por decidir.</summary>
public partial class ContratosAccesoPantallasTests
{
    [Theory]
    [InlineData(1, "1 asignación por decidir")]
    [InlineData(3, "3 asignaciones por decidir")]
    public void Un_contrato_con_asignaciones_por_decidir_lo_avisa_en_su_fila(int cuantas, string motivo)
    {
        Preparar(Contrato(fin: FinLejano) with { AsignacionesPorDecidir = cuantas });

        var cut = Cargada(Render<ContratosAccesoLista>());

        var estado = EstadoDe(cut, "Activo");
        estado.Motivo.Should().Be(motivo);
        estado.Correcto.Should().BeFalse("hay algo pendiente en el contrato");
        estado.Tono.Should().Be(TonoBadge.Advertencia);
        cut.Find("td.col-estado .estado-fila-motivo").TextContent.Should().Be(motivo);
        cut.Find("tbody tr").ClassList.Should().Contain("fila-tintada-aviso");
    }

    [Fact]
    public void Un_contrato_general_suma_las_de_sus_Empresas_contratistas()
    {
        var (primero, segundo) = GeneralDeDosEmpresas();
        var mediador = Preparar(primero with { AsignacionesPorDecidir = 2 }, segundo with { AsignacionesPorDecidir = 3 });
        mediador.NombresPorContrato[segundo.Id] = NombresDeAndamios(segundo.Id);

        var cut = Cargada(Render<ContratosAccesoLista>());

        EstadoDe(cut, "Activo").Motivo.Should().Be("5 asignaciones por decidir");
    }

    [Fact]
    public void Las_asignaciones_y_el_vencimiento_de_una_Participacion_se_avisan_juntos_sin_dar_por_vencido_el_general()
    {
        var (primero, segundo) = GeneralDeDosEmpresas();
        var inicio = DiaDeNegocio.Hoy().AddDays(-10);
        var mediador = Preparar(primero with { AsignacionesPorDecidir = 1 }, segundo with
        {
            FechaInicio = inicio,
            FechaFin = inicio.AddDays(1),
            InicioGeneralSiAcotado = inicio,
            FinGeneralSiAcotado = FinLejano,
            VencidoSinCierre = true
        });
        mediador.NombresPorContrato[segundo.Id] = NombresDeAndamios(segundo.Id);

        var fila = EstadoDe(Cargada(Render<ContratosAccesoLista>()), "Activo");

        fila.Correcto.Should().BeFalse();
        fila.Tono.Should().Be(TonoBadge.Advertencia);
        fila.Motivo.Should().Be("1 asignación por decidir · Hay Participaciones vencidas sin cerrar");
    }

    [Fact]
    public void Las_asignaciones_por_decidir_van_las_primeras_del_motivo()
    {
        var (primero, segundo) = GeneralDeDosEmpresas(segundaVinculada: false);
        var mediador = Preparar(primero with { AsignacionesPorDecidir = 2 }, segundo);
        mediador.NombresPorContrato[segundo.Id] = NombresDeAndamios(segundo.Id);

        var cut = Cargada(Render<ContratosAccesoLista>());

        EstadoDe(cut, "Activo").Motivo.Should().Be("2 asignaciones por decidir · 1 Empresa contratista sin vincular");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void Sin_cifra_o_sin_asignaciones_por_decidir_la_fila_no_avisa(int? cuantas)
    {
        Preparar(Contrato(fin: FinLejano) with { AsignacionesPorDecidir = cuantas });

        var cut = Cargada(Render<ContratosAccesoLista>());

        var estado = EstadoDe(cut, "Activo");
        estado.Motivo.Should().BeNull();
        estado.Correcto.Should().BeTrue();
        cut.Find("tbody tr").ClassList.Should().NotContain("fila-tintada-aviso");
    }

    [Theory]
    [InlineData("es-ES", 1, false, "1 asignación por decidir")]
    [InlineData("es-ES", 2, true, "2 asignaciones por decidir · Fin superado sin cerrar")]
    [InlineData("ca-ES", 1, false, "1 assignació per decidir")]
    [InlineData("ca-ES", 2, false, "2 assignacions per decidir")]
    public void El_motivo_de_las_asignaciones_por_decidir_esta_en_los_dos_idiomas_y_delante_del_fin_superado(
        string cultura, int cuantas, bool vencido, string esperado)
    {
        using var _ = new CulturaTemporal(cultura);
        var textos = Services.GetRequiredService<IStringLocalizer<TextosContratosAcceso>>();
        var fila = new ContratoAccesoFila(Contrato(EstadoContratoAcceso.Activo, FinLejano) with
        {
            VencidoSinCierre = vencido,
            AsignacionesPorDecidir = cuantas
        }, null, null, null, null);

        ListadoContratosAcceso.Motivo(ListadoContratosAcceso.Agrupar([fila]).Single(), textos).Should().Be(esperado);
    }
}
