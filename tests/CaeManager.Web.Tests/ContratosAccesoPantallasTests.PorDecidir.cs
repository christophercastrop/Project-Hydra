using Bunit;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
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
        var mediador = Preparar(Contrato(fin: FinLejano));
        mediador.PorDecidir[ContratoId] = cuantas;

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
        var mediador = Preparar(primero, segundo);
        mediador.NombresPorContrato[segundo.Id] = NombresDeAndamios(segundo.Id);
        mediador.PorDecidir[primero.Id] = 2;
        mediador.PorDecidir[segundo.Id] = 3;

        var cut = Cargada(Render<ContratosAccesoLista>());

        EstadoDe(cut, "Activo").Motivo.Should().Be("5 asignaciones por decidir");
    }

    [Fact]
    public void Las_asignaciones_por_decidir_van_las_primeras_del_motivo()
    {
        var (primero, segundo) = GeneralDeDosEmpresas(segundaVinculada: false);
        var mediador = Preparar(primero, segundo);
        mediador.NombresPorContrato[segundo.Id] = NombresDeAndamios(segundo.Id);
        mediador.PorDecidir[primero.Id] = 2;

        var cut = Cargada(Render<ContratosAccesoLista>());

        EstadoDe(cut, "Activo").Motivo.Should().Be("2 asignaciones por decidir · 1 Empresa contratista sin vincular");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sin_asignaciones_por_decidir_o_si_el_recuento_falla_la_fila_no_avisa(bool falla)
    {
        var mediador = Preparar(new MediadorDePrueba { Contratos = [Contrato(fin: FinLejano)], FallaElRecuentoPorDecidir = falla });
        if (falla)
            mediador.PorDecidir[ContratoId] = 4;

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
        var fila = new ContratoAccesoFila(Contrato(EstadoContratoAcceso.Activo, FinLejano) with { VencidoSinCierre = vencido },
            null, null, null, null)
        { AsignacionesPorDecidir = cuantas };

        ListadoContratosAcceso.Motivo(ListadoContratosAcceso.Agrupar([fila]).Single(), textos).Should().Be(esperado);
    }

    [Theory]
    [InlineData("cond-tipo", "Tipo de contrato")]
    [InlineData("cond-propia", null)]
    public void Los_grupos_de_opciones_de_las_condiciones_tienen_nombre(string grupo, string? nombre)
    {
        Preparar();
        var cut = Render<EditarCondicionesContratoDrawer>(p => p
            .Add(d => d.Contrato, Contrato())
            .Add(d => d.Visible, true));

        var contenedor = cut.Find($"input[name='{grupo}']").Closest("[role='group']");
        contenedor.Should().NotBeNull();
        var rotulo = cut.Find("#" + contenedor!.GetAttribute("aria-labelledby")).TextContent.Trim();
        rotulo.Should().NotBeEmpty();
        if (nombre is not null)
            rotulo.Should().Be(nombre);
    }

    [Fact]
    public void La_columna_de_acciones_del_listado_tiene_texto_para_el_lector_de_pantalla()
    {
        Preparar(Contrato(fin: FinLejano));
        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.WaitForAssertion(() => cut.Find("th.cac-col-ficha .visually-hidden").TextContent.Trim().Should().NotBeEmpty(),
            TimeSpan.FromSeconds(5));
    }
}
