using System.Globalization;
using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Xunit;

namespace CaeManager.Web.Tests;

public sealed partial class InboundAsignacionesContratoTecTests
{
    private static PlanDocumentalTecDto PlanDelContrato(params PlanSujetoTecDto[] sujetos) =>
        new(ContratoId, "Centro de prueba", SituacionLecturaTec.Vigente, sujetos)
        {
            Contrato = new(CentroId, null, "Activo", new DateOnly(2026, 1, 1), null, true)
        };

    private static TareaRequerimientoTecDto Tarea(string nombre, TareaDocumentalTec tarea,
        params OpcionFormularioCentroTec[] formularios) =>
        new(Guid.NewGuid(), Guid.NewGuid(), nombre, tarea, false, false, null) { Formularios = formularios };

    [Fact]
    public void Al_incorporar_un_trabajador_se_actualizan_las_tareas_de_cada_persona()
    {
        var mediador = new MediadorFijo { Plan = PlanDelContrato() };
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble, mediador);
        cut.Find(".plan").TextContent.Should().Contain("No hay requerimientos visibles");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores").Click();
        Marcar(cut, MarcosId);
        doble.Servidor = Detalle(asignaciones:
        [
            new(AsignacionPendienteId, "Persona incorporada", null, string.Empty, false, false),
            new(AsignacionConfirmadaId, "Otra persona", null, string.Empty, false, true)
        ]);
        mediador.Plan = PlanDelContrato(
            new(SujetoRequerimientoTec.Trabajador, MarcosId, "Persona incorporada", true,
                [Tarea("Formación", TareaDocumentalTec.Renovar), Tarea("Ficha", TareaDocumentalTec.Completar)]),
            new(SujetoRequerimientoTec.Trabajador, LuciaId, "Otra persona", false, []));
        Primario(cut).Click();

        mediador.Recibidos.OfType<ObtenerPlanDocumentalTecQuery>().Select(p => p.ContratoAccesoId)
            .Should().Equal(ContratoId, ContratoId);
        var filas = cut.FindAll(".plan article");
        filas.Should().HaveCount(2);
        filas[0].TextContent.Should().Contain("Persona incorporada").And.Contain("pendiente de confirmación");
        filas[0].QuerySelectorAll("li")[0].TextContent.Should().Contain("Formación").And.Contain("Pendiente de renovar");
        filas[0].QuerySelectorAll("li")[1].TextContent.Should().Contain("Ficha").And.Contain("Pendiente de completar");
        filas[1].TextContent.Should().Contain("Otra persona").And.Contain("No hay requerimientos visibles").And.NotContain("Ficha");
    }

    [Fact]
    public void Al_recargar_se_distingue_un_plan_no_disponible_de_un_plan_sin_tareas()
    {
        var mediador = new MediadorFijo { Plan = PlanDelContrato() };
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        cut.Find(".plan").TextContent.Should().Contain("No hay requerimientos visibles");
        mediador.Plan = null;
        Recargar(cut).Find("button").Click();
        cut.Find(".plan").TextContent.Should().Contain("Recarga el contrato").And.NotContain("No hay requerimientos visibles");
        cut.FindAll("[data-asignacion]").Should().HaveCount(2);
    }

    [Fact]
    public void Las_tareas_y_las_opciones_de_descarga_se_muestran_en_catalan()
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            var opcion = new OpcionFormularioCentroTec(Guid.NewGuid(), Guid.NewGuid(), "es", false);
            var mediador = new MediadorFijo
            {
                Plan = PlanDelContrato(new PlanSujetoTecDto(SujetoRequerimientoTec.Trabajador, LuciaId, "Persona", false,
                    [Tarea("Fitxa", TareaDocumentalTec.Corregir, opcion)]))
            };
            var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
            cut.Find(".plan").TextContent.Should().Contain("Tasques documentals del contracte").And.Contain("Pendent de corregir");
            cut.Find(".plan button").TextContent.Should().Contain("Descarrega el formulari").And.Contain(CultureInfo.GetCultureInfo("es").NativeName);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void El_formulario_de_empresa_se_solicita_en_el_idioma_elegido_con_los_datos_precargados()
    {
        var requisito = Guid.NewGuid();
        var catalan = new OpcionFormularioCentroTec(Guid.NewGuid(), requisito, "ca", false);
        var mediador = new MediadorFijo
        {
            Plan = PlanDelContrato(new PlanSujetoTecDto(SujetoRequerimientoTec.Empresa, Guid.NewGuid(), "Empresa de prueba", false,
                [Tarea("Declaración", TareaDocumentalTec.Subir, new(Guid.NewGuid(), requisito, "es", false), catalan)]))
        };
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        var opciones = cut.FindAll(".plan button");
        opciones.Should().HaveCount(2);
        opciones.Single(b => b.TextContent.Contains(CultureInfo.GetCultureInfo("ca").NativeName, StringComparison.Ordinal)).Click();

        var consulta = mediador.Recibidos.OfType<DescargarFormularioCentroTecQuery>().Single();
        consulta.ContratoAccesoId.Should().Be(ContratoId);
        consulta.PublicacionId.Should().Be(catalan.PublicacionId);
        consulta.Idioma.Should().Be("ca");
        consulta.Trabajadores.Should().BeEmpty();
        consulta.Ediciones.Should().BeEmpty();
        cut.Find(".plan [role=status]").TextContent.Should().Contain("No se ha podido descargar");
    }

    [Fact]
    public void El_pdf_del_trabajador_conserva_la_reserva_durante_la_descarga_y_avisa_de_los_campos_vacios()
    {
        var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");
        var envio = modulo.SetupVoid("descargarPdf", _ => true);
        var opcion = new OpcionFormularioCentroTec(Guid.NewGuid(), Guid.NewGuid(), "es", true);
        var tarea = Tarea("Registro", TareaDocumentalTec.Subir, opcion);
        var presupuesto = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        var copia = new PdfFormularioCentroTec([1, 2, 3], [LuciaId], [new(Guid.NewGuid(), LuciaId)], []);
        presupuesto.TryReservar(copia.Pdf.Length, out var reserva).Should().BeTrue();
        using var descarga = CrearDescarga(opcion, tarea, copia, reserva);
        var mediador = new MediadorFijo
        {
            Descarga = descarga,
            Plan = PlanDelContrato(
                new(SujetoRequerimientoTec.Trabajador, LuciaId, "Persona seleccionada", false, [tarea]),
                new(SujetoRequerimientoTec.Trabajador, AnaId, "Otra persona", false, []))
        };
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        cut.Find(".plan button").Click();
        var consulta = mediador.Recibidos.OfType<DescargarFormularioCentroTecQuery>().Single();
        consulta.Trabajadores.Should().Equal(LuciaId);
        consulta.PublicacionId.Should().Be(opcion.PublicacionId);
        consulta.Ediciones.Should().BeEmpty();
        var llamada = modulo.Invocations["descargarPdf"].Single();
        llamada.Arguments[0].Should().Be("formulario-es.pdf");
        llamada.Arguments[1].Should().BeOfType<DotNetStreamReference>();
        presupuesto.Reservado.Should().Be(copia.Pdf.Length);
        envio.SetVoidResult();
        cut.WaitForAssertion(() => cut.Find(".plan [role=status]").TextContent.Should().Contain("campos obligatorios sin rellenar"));
        presupuesto.Reservado.Should().Be(0);
        copia.Pdf.Should().OnlyContain(b => b == 0);
    }

    private static DescargaFormularioCentroTec CrearDescarga(OpcionFormularioCentroTec opcion, TareaRequerimientoTecDto tarea,
        PdfFormularioCentroTec copia, ReservaMemoriaDocumentos reserva)
    {
        var edicion = new EdicionFormularioCentroTec(Guid.NewGuid(), ContratoId, opcion.RequisitoId, tarea.TipoDocumentoId,
            "Trabajador", opcion.PublicacionId, opcion.Idioma, Guid.NewGuid(), 1, string.Empty, "PdfVisual", 1, 1,
            new DateOnly(2026, 1, 1), null, null, "[]");
        var constructor = typeof(DescargaFormularioCentroTec).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        return (DescargaFormularioCentroTec)constructor.Invoke([edicion, new[] { copia }, reserva, CentroId, Guid.NewGuid(),
            new Dictionary<Guid, Guid> { [LuciaId] = AsignacionConfirmadaId }]);
    }
}
