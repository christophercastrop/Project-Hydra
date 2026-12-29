using System.Globalization;
using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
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
            new(AsignacionPendienteId, "Persona incorporada", null, string.Empty, null, false),
            new(AsignacionConfirmadaId, "Otra persona", null, string.Empty, null, true)
        ]);
        mediador.Plan = PlanDelContrato(
            new(SujetoRequerimientoTec.Trabajador, MarcosId, "Persona incorporada", true,
                [Tarea("Formación", TareaDocumentalTec.Renovar), Tarea("Ficha", TareaDocumentalTec.Completar)]),
            new(SujetoRequerimientoTec.Trabajador, LuciaId, "Otra persona", false, []));
        Primario(cut).Click();

        cut.Find($"tr[data-asignacion='{AsignacionPendienteId}']").TextContent.Should().Contain("Persona incorporada").And.Contain("Pendiente de confirmar");
        cut.Find($"tr[data-asignacion='{AsignacionConfirmadaId}']").TextContent.Should().Contain("Otra persona").And.Contain("Asignado");
        mediador.Recibidos.OfType<ObtenerPlanDocumentalTecQuery>().Select(p => p.ContratoAccesoId)
            .Should().Equal(ContratoId, ContratoId);
        var filas = cut.FindAll(".plan article");
        filas.Should().HaveCount(2);
        filas[0].TextContent.Should().Contain("Persona incorporada").And.Contain("pendiente de confirmación");
        filas[0].QuerySelectorAll("tbody tr")[0].TextContent.Should().Contain("Formación").And.Contain("Pendiente de renovar");
        filas[0].QuerySelectorAll("tbody tr")[1].TextContent.Should().Contain("Ficha").And.Contain("Pendiente de completar");
        filas[1].TextContent.Should().Contain("Otra persona").And.Contain("No hay requerimientos visibles").And.NotContain("Ficha");
    }

    [Fact]
    public void Requisitos_muestra_la_tabla_del_sujeto_con_tonos_y_sin_releer_al_cambiar()
    {
        var mediador = new MediadorFijo
        {
            Plan = PlanDelContrato(new PlanSujetoTecDto(SujetoRequerimientoTec.Trabajador, MarcosId, "Persona", false,
                [Tarea("Ficha", TareaDocumentalTec.Subir), Tarea("Alta", TareaDocumentalTec.Validado)]))
        };
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        var tabs = cut.FindAll("[role=tab]");
        tabs.Select(t => t.TextContent.Trim()).Should().Equal("Trabajadores", "Requisitos");
        tabs.Select(t => t.GetAttribute("aria-selected")).Should().Equal("true", "false");
        cut.Find("[hidden] > .plan").Should().NotBeNull();
        tabs[1].Click();
        cut.FindAll("[role=tab]").Select(t => t.GetAttribute("aria-selected")).Should().Equal("false", "true");
        cut.FindAll("[hidden] > .plan").Should().BeEmpty();
        cut.FindAll(".plan article table th").Should().HaveCount(2);
        cut.FindAll(".plan article table tbody td").Should().HaveCount(4);
        cut.Find(".plan article table .badge-advertencia").TextContent.Should().Contain("Pendiente de subir");
        cut.Find(".plan article table .badge-exito").TextContent.Should().Contain("Validado");
        mediador.Recibidos.OfType<ObtenerPlanDocumentalTecQuery>().Should().ContainSingle();
    }

    [Fact]
    public void Cada_tarea_del_plan_lleva_a_su_requerimiento()
    {
        var formacion = Tarea("Formación", TareaDocumentalTec.Renovar);
        var ficha = Tarea("Ficha", TareaDocumentalTec.Completar);
        var mediador = new MediadorFijo
        {
            Plan = PlanDelContrato(new PlanSujetoTecDto(SujetoRequerimientoTec.Trabajador, MarcosId, "Persona incorporada", false, [formacion, ficha]))
        };

        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);

        cut.FindAll(".plan tbody tr a").Select(a => (a.TextContent, a.GetAttribute("href"))).Should().Equal(
            ("Formación", $"/inbound/requerimientos?detalle={formacion.RequerimientoId}"),
            ("Ficha", $"/inbound/requerimientos?detalle={ficha.RequerimientoId}"));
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
            cut.Find(".plan button").TextContent.Should().Contain("Descarrega el formulari individual").And.Contain(CultureInfo.GetCultureInfo("es").NativeName);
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
        var tarea = Tarea("Declaración", TareaDocumentalTec.Subir, new(Guid.NewGuid(), requisito, "es", false), catalan);
        var esperado = CrearPdf();
        var copia = new PdfFormularioCentroTec(esperado.ToArray(), [], [], []);
        var presupuesto = Presupuesto();
        using var descarga = CrearDescarga(catalan, tarea, copia, presupuesto);
        var modulo = ConModuloDePdf();
        var lectura = modulo.Lectura;
        var mediador = new MediadorFijo
        {
            Descarga = descarga,
            Plan = PlanDelContrato(new PlanSujetoTecDto(SujetoRequerimientoTec.Empresa, Guid.NewGuid(), "Empresa de prueba", false, [tarea]))
        };
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        var opciones = cut.FindAll(".plan button");
        opciones.Should().HaveCount(2);
        opciones.Single(b => b.TextContent.Contains(CultureInfo.GetCultureInfo("ca").NativeName, StringComparison.Ordinal)).Click();

        var consulta = mediador.Recibidos.OfType<GenerarFormularioCentroTecCommand>().Single().Solicitud;
        consulta.ContratoAccesoId.Should().Be(ContratoId);
        consulta.PublicacionId.Should().Be(catalan.PublicacionId);
        consulta.Idioma.Should().Be("ca");
        consulta.Trabajadores.Should().BeEmpty();
        consulta.Ediciones.Should().BeEmpty();
        LeerPdf(modulo.Argumentos.Single()).Should().Equal(esperado);
        presupuesto.Reservado.Should().Be(esperado.Length);
        var preparado = new PdfPreparado();
        lectura.SetResult(preparado);
        cut.WaitForAssertion(() => presupuesto.Reservado.Should().Be(0));
        preparado.Nombre.Should().Be($"formulario-ca-{descarga.Generaciones.Single():N}.pdf");
        copia.Pdf.Should().OnlyContain(b => b == 0);
        cut.FindAll(".plan [role=status]").Should().BeEmpty();
    }

    [Fact]
    public void Cada_boton_de_descarga_individual_dice_de_que_documento_y_de_quien_es()
    {
        OpcionFormularioCentroTec Opcion() => new(Guid.NewGuid(), Guid.NewGuid(), "es", false);
        PlanSujetoTecDto Persona(Guid id, string nombre) => new(SujetoRequerimientoTec.Trabajador, id, nombre, false,
            [Tarea("Ficha", TareaDocumentalTec.Subir, Opcion()), Tarea("Formación", TareaDocumentalTec.Subir, Opcion())]);
        var mediador = new MediadorFijo { Plan = PlanDelContrato(Persona(LuciaId, "Primera"), Persona(MarcosId, "Segunda")) };

        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);

        var nombres = cut.FindAll(".plan tbody tr button").Select(b => b.GetAttribute("aria-label")).ToList();
        nombres.Should().HaveCount(4).And.OnlyHaveUniqueItems();
        nombres[1].Should().StartWith("Descargar formulario individual").And.EndWith("Formación, Primera");
    }

    /// <summary>Se distinguen con el documento enmascarado, el mismo que ya enseña la tabla de la ficha.</summary>
    [Fact]
    public void Dos_personas_que_se_llaman_igual_se_distinguen_al_elegir_y_al_descargar()
    {
        var requisito = Guid.NewGuid();
        var colectivo = new OpcionFormularioCentroTec(Guid.NewGuid(), requisito, "es", true);
        var tarea = Tarea("Ficha", TareaDocumentalTec.Subir, colectivo, new(Guid.NewGuid(), requisito, "es", false));
        PlanSujetoTecDto Persona(Guid id, Guid asignacion) =>
            new(SujetoRequerimientoTec.Trabajador, id, "Ana Gil", false, [tarea with { RequerimientoId = Guid.NewGuid() }]) { AsignacionId = asignacion };
        var detalle = Detalle(asignaciones:
        [
            new(AsignacionConfirmadaId, "Ana Gil", null, "****678Z", TipoDocumento: TipoDocumentoTrabajador.Dni, Confirmada: true),
            new(AsignacionPendienteId, "Ana Gil", null, "****772D", TipoDocumento: TipoDocumentoTrabajador.Nie, Confirmada: true)
        ]);
        var mediador = new MediadorFijo { Plan = PlanDelContrato(Persona(LuciaId, AsignacionConfirmadaId), Persona(MarcosId, AsignacionPendienteId)) };
        var cut = Pintar(new AsignacionesDoble(detalle), mediador);

        cut.FindAll(".plan h3").Select(t => t.TextContent).Should().OnlyHaveUniqueItems();
        cut.FindAll(".plan tbody tr button").Select(b => b.GetAttribute("aria-label")).Should().HaveCount(2).And.OnlyHaveUniqueItems();
        var casillas = cut.FindAll(".plan fieldset input");
        casillas.Select(c => c.GetAttribute("aria-label")).Should().HaveCount(2).And.OnlyHaveUniqueItems();
        casillas.Single(c => c.GetAttribute("aria-label")!.Contains("NIE ****772D")).Change(true);
        cut.Find(".plan fieldset button").Click();
        mediador.Recibidos.OfType<GenerarFormularioCentroTecCommand>().Single().Solicitud.Trabajadores.Should().Equal(MarcosId);
    }

    [Fact]
    public void Al_cambiar_la_seleccion_se_quita_el_aviso_de_la_descarga_anterior()
    {
        var opcion = new OpcionFormularioCentroTec(Guid.NewGuid(), Guid.NewGuid(), "es", true);
        var tarea = Tarea("Registro", TareaDocumentalTec.Subir, opcion);
        PlanSujetoTecDto Persona(Guid id, string nombre) =>
            new(SujetoRequerimientoTec.Trabajador, id, nombre, false, [tarea with { RequerimientoId = Guid.NewGuid() }]);
        var cut = Pintar(new AsignacionesDoble(Detalle()), new MediadorFijo { Plan = PlanDelContrato(Persona(LuciaId, "Primera"), Persona(MarcosId, "Segunda")) });
        cut.FindAll(".plan fieldset input")[0].Change(true);
        cut.Find(".plan fieldset button").Click();
        cut.Find(".plan fieldset .aviso").TextContent.Should().Contain("No se ha podido descargar");

        cut.FindAll(".plan fieldset input")[1].Change(true);

        cut.FindAll(".plan fieldset .aviso").Should().BeEmpty();
    }

    /// <summary>
    /// Un navegador que no llega a cargar el módulo no retiene ni los botones ni la memoria: a la vuelta del plazo se puede
    /// repetir. La llamada pendiente solo acaba por cancelación.
    /// </summary>
    [Fact]
    public async Task Si_el_navegador_no_carga_el_modulo_a_tiempo_se_suelta_la_reserva_y_se_puede_repetir()
    {
        var reloj = new RelojConPlazos();
        Services.AddSingleton<TimeProvider>(reloj);
        var js = new JsQueNoCargaElModulo(JSInterop.JSRuntime);
        Services.AddSingleton<IJSRuntime>(js);
        var opcion = new OpcionFormularioCentroTec(Guid.NewGuid(), Guid.NewGuid(), "es", false);
        var tarea = Tarea("Ficha", TareaDocumentalTec.Subir, opcion);
        var presupuesto = Presupuesto();
        using var descarga = CrearDescarga(opcion, tarea, new PdfFormularioCentroTec(CrearPdf(), [LuciaId], [], []), presupuesto);
        var cut = Pintar(new AsignacionesDoble(Detalle()), new MediadorFijo
        {
            Descarga = descarga,
            Plan = PlanDelContrato(new PlanSujetoTecDto(SujetoRequerimientoTec.Trabajador, LuciaId, "Persona", false, [tarea]))
        });
        var pendiente = cut.Find(".plan button").ClickAsync(new());
        await js.Pedido.Task;
        presupuesto.Reservado.Should().BePositive();

        await cut.InvokeAsync(() => reloj.Avanzar(TimeSpan.FromMinutes(1)));
        await pendiente.WaitAsync(TimeSpan.FromSeconds(10));

        presupuesto.Reservado.Should().Be(0);
        cut.Find(".plan button").HasAttribute("disabled").Should().BeFalse();
        cut.Find(".plan .aviso").TextContent.Should().Contain("No se ha podido descargar");
    }

    private sealed class JsQueNoCargaElModulo(IJSRuntime resto) : IJSRuntime
    {
        public TaskCompletionSource Pedido { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier != "import" || args is not ["./js/descarga-pdf-unido.js"])
                return await resto.InvokeAsync<TValue>(identifier, cancellationToken, args);
            Pedido.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("La espera solo acaba por cancelación.");
        }
    }

    [Fact]
    public void La_empresa_puede_volver_a_intentar_la_descarga_si_la_generacion_falla()
    {
        var opcion = new OpcionFormularioCentroTec(Guid.NewGuid(), Guid.NewGuid(), "es", false);
        var tarea = Tarea("Declaración", TareaDocumentalTec.Subir, opcion);
        var mediador = new MediadorFijo
        {
            Plan = PlanDelContrato(new PlanSujetoTecDto(SujetoRequerimientoTec.Empresa, Guid.NewGuid(), "Empresa de prueba", false, [tarea]))
        };
        var preparado = new PdfPreparado();
        var modulo = ConModuloDePdf();
        modulo.Lectura.SetResult(preparado);
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        cut.Find(".plan button").Click();

        cut.Find(".plan [role=status]").TextContent.Should().Contain("No se ha podido descargar");
        modulo.Argumentos.Should().BeEmpty();

        using var descarga = CrearDescarga(opcion, tarea, new PdfFormularioCentroTec(CrearPdf(), [], [], []), Presupuesto());
        mediador.Descarga = descarga;
        cut.Find(".plan button").Click();

        cut.WaitForAssertion(() => preparado.Nombre.Should().NotBeNull());
        mediador.Recibidos.OfType<GenerarFormularioCentroTecCommand>().Should().HaveCount(2);
        cut.FindAll(".plan [role=status]").Should().BeEmpty();
    }

    [Fact]
    public void El_pdf_del_trabajador_conserva_la_reserva_durante_la_descarga_y_avisa_de_los_campos_vacios()
    {
        var modulo = ConModuloDePdf();
        var lectura = modulo.Lectura;
        var opcion = new OpcionFormularioCentroTec(Guid.NewGuid(), Guid.NewGuid(), "es", true);
        var tarea = Tarea("Registro", TareaDocumentalTec.Subir, opcion);
        var presupuesto = Presupuesto();
        var esperado = CrearPdf();
        var copia = new PdfFormularioCentroTec(esperado.ToArray(), [LuciaId], [new(Guid.NewGuid(), LuciaId)], []);
        using var descarga = CrearDescarga(opcion, tarea, copia, presupuesto);
        var mediador = new MediadorFijo
        {
            Descarga = descarga,
            Plan = PlanDelContrato(
                new(SujetoRequerimientoTec.Trabajador, LuciaId, "Persona seleccionada", false, [tarea]),
                new(SujetoRequerimientoTec.Trabajador, AnaId, "Otra persona", false, []))
        };
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        cut.Find(".plan button").Click();
        var consulta = mediador.Recibidos.OfType<GenerarFormularioCentroTecCommand>().Single().Solicitud;
        consulta.Trabajadores.Should().Equal(LuciaId);
        consulta.PublicacionId.Should().Be(opcion.PublicacionId);
        consulta.Ediciones.Should().BeEmpty();
        LeerPdf(modulo.Argumentos.Single()).Should().Equal(esperado);
        presupuesto.Reservado.Should().Be(copia.Pdf.Length);
        var preparado = new PdfPreparado();
        lectura.SetResult(preparado);
        cut.WaitForAssertion(() => cut.Find(".plan [role=status]").TextContent.Should().Contain("campos obligatorios sin rellenar"));
        preparado.Nombre.Should().Be($"formulario-es-{descarga.Generaciones.Single():N}.pdf");
        preparado.Seccion.Should().BeOfType<ElementReference>();
        preparado.Cancelacion.CanBeCanceled.Should().BeTrue();
        presupuesto.Reservado.Should().Be(0);
        copia.Pdf.Should().OnlyContain(b => b == 0);
    }

    [Fact]
    public void El_formulario_colectivo_incluye_solo_las_personas_elegidas_para_esa_publicacion()
    {
        var opcion = new OpcionFormularioCentroTec(Guid.NewGuid(), Guid.NewGuid(), "es", true);
        var tarea = Tarea("Registro", TareaDocumentalTec.Subir, opcion);
        PlanSujetoTecDto Persona(Guid id, string nombre, OpcionFormularioCentroTec formulario, bool pendiente = false) =>
            new(SujetoRequerimientoTec.Trabajador, id, nombre, pendiente,
                [tarea with { RequerimientoId = Guid.NewGuid(), Formularios = [formulario] }]);
        var copia = new PdfFormularioCentroTec(CrearPdf(), [LuciaId, MarcosId], [], []);
        using var descarga = CrearDescarga(opcion, tarea, copia, Presupuesto());
        var preparado = new PdfPreparado();
        var modulo = ConModuloDePdf();
        modulo.Lectura.SetResult(preparado);
        var mediador = new MediadorFijo
        {
            Descarga = descarga,
            Plan = PlanDelContrato(
                Persona(LuciaId, "Primera", opcion),
                Persona(AnaId, "Segunda", opcion),
                Persona(MarcosId, "Tercera", opcion),
                Persona(Guid.NewGuid(), "Cuarta", opcion with { PublicacionId = Guid.NewGuid() }),
                Persona(Guid.NewGuid(), "Quinta", opcion, pendiente: true))
        };
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        var grupos = cut.FindAll(".plan fieldset");
        grupos.Should().HaveCount(2);
        var grupo = grupos[0];
        grupo.QuerySelectorAll("label").Select(l => l.TextContent.Trim()).Should().Equal("Primera", "Segunda", "Tercera");
        grupo.QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        cut.FindAll(".plan fieldset input")[0].Change(true);
        cut.FindAll(".plan fieldset input")[2].Change(true);
        cut.Find(".plan fieldset button").Click();

        var solicitud = mediador.Recibidos.OfType<GenerarFormularioCentroTecCommand>().Single().Solicitud;
        solicitud.PublicacionId.Should().Be(opcion.PublicacionId);
        solicitud.Trabajadores.Should().Equal(LuciaId, MarcosId);
        solicitud.Ediciones.Should().BeEmpty();
        preparado.Nombre.Should().Be($"formulario-es-{descarga.Generaciones.Single():N}.pdf");
    }

    [Fact]
    public async Task Al_recargar_se_termina_de_leer_el_pdf_y_se_descarta_la_descarga_del_plan_anterior()
    {
        var modulo = ConModuloDePdf();
        var lectura = modulo.Lectura;
        var opcion = new OpcionFormularioCentroTec(Guid.NewGuid(), Guid.NewGuid(), "es", false);
        var tarea = Tarea("Ficha", TareaDocumentalTec.Subir, opcion);
        var presupuesto = Presupuesto();
        var esperado = CrearPdf();
        var copia = new PdfFormularioCentroTec(esperado.ToArray(), [LuciaId], [new(Guid.NewGuid(), LuciaId)], []);
        using var descarga = CrearDescarga(opcion, tarea, copia, presupuesto);
        var mediador = new MediadorFijo
        {
            Descarga = descarga,
            Plan = PlanDelContrato(new PlanSujetoTecDto(SujetoRequerimientoTec.Trabajador, LuciaId, "Persona", false, [tarea]))
        };
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        cut.Find(".plan button").TextContent.Should().Contain("Descargar formulario individual");
        var pendiente = cut.Find(".plan button").ClickAsync(new());
        cut.WaitForAssertion(() => modulo.Argumentos.Should().ContainSingle());
        var solicitud = mediador.Recibidos.OfType<GenerarFormularioCentroTecCommand>().Single().Solicitud;
        solicitud.Trabajadores.Should().Equal(LuciaId);
        solicitud.PublicacionId.Should().Be(opcion.PublicacionId);
        mediador.Plan = PlanDelContrato();
        Recargar(cut).Find("button").Click();
        cut.Find(".plan").TextContent.Should().Contain("No hay requerimientos visibles");
        presupuesto.Reservado.Should().Be(esperado.Length);
        LeerPdf(modulo.Argumentos.Single()).Should().Equal(esperado);
        var preparado = new PdfPreparado();
        lectura.SetResult(preparado);
        await pendiente;

        cut.WaitForAssertion(() => presupuesto.Reservado.Should().Be(0));
        preparado.Desechado.Should().BeTrue();
        preparado.Nombre.Should().BeNull();
        copia.Pdf.Should().OnlyContain(b => b == 0);
        cut.FindAll(".plan [role=status]").Should().BeEmpty();
    }

    private ModuloPdf ConModuloDePdf()
    {
        var modulo = new ModuloPdf();
        Services.AddSingleton<IJSRuntime>(new JsConModuloPdf(JSInterop.JSRuntime, modulo));
        return modulo;
    }

    private sealed class JsConModuloPdf(IJSRuntime resto, ModuloPdf modulo) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            identifier == "import" && args is ["./js/descarga-pdf-unido.js"]
                ? ValueTask.FromResult((TValue)(object)modulo)
                : resto.InvokeAsync<TValue>(identifier, cancellationToken, args);
    }

    private sealed class ModuloPdf : IJSObjectReference
    {
        public TaskCompletionSource<IJSObjectReference> Lectura { get; } = new();
        public List<object?> Argumentos { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier != "prepararPdf" || args is not [var referencia])
                throw new InvalidOperationException(identifier);
            Argumentos.Add(referencia);
            return (TValue)await Lectura.Task;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static byte[] CrearPdf()
    {
        using var documento = new PdfSharp.Pdf.PdfDocument();
        documento.AddPage();
        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }

    private static byte[] LeerPdf(object? argumento)
    {
        var referencia = argumento.Should().BeOfType<DotNetStreamReference>().Which;
        using var pdf = new MemoryStream();
        referencia.Stream.CopyTo(pdf);
        return pdf.ToArray();
    }

    private sealed class PdfPreparado : IJSObjectReference
    {
        public string? Nombre { get; private set; }
        public object? Seccion { get; private set; }
        public CancellationToken Cancelacion { get; private set; }
        public bool Desechado { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier != "descargarPdf" || args is not [string nombre, ElementReference seccion])
                throw new InvalidOperationException(identifier);
            Nombre = nombre;
            Seccion = seccion;
            Cancelacion = cancellationToken;
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask DisposeAsync()
        {
            Desechado = true;
            return ValueTask.CompletedTask;
        }
    }

    private static PresupuestoMemoriaDocumentos Presupuesto() =>
        new(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);

    private static DescargaFormularioCentroTec CrearDescarga(OpcionFormularioCentroTec opcion, TareaRequerimientoTecDto tarea,
        PdfFormularioCentroTec copia, PresupuestoMemoriaDocumentos presupuesto)
    {
        presupuesto.TryReservar(copia.Pdf.Length, out var reserva).Should().BeTrue();
        var edicion = new EdicionFormularioCentroTec(Guid.NewGuid(), ContratoId, opcion.RequisitoId, tarea.TipoDocumentoId,
            copia.Trabajadores.Count == 0 ? "Empresa" : "Trabajador", opcion.PublicacionId, opcion.Idioma,
            Guid.NewGuid(), 1, string.Empty, "PdfVisual", opcion.Colectivo ? 1 : null, opcion.Colectivo ? 1 : null,
            new DateOnly(2026, 1, 1), null, null, "[]");
        var constructor = typeof(DescargaFormularioCentroTec).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var descarga = (DescargaFormularioCentroTec)constructor.Invoke([edicion, new[] { copia }, reserva, CentroId, Guid.NewGuid(),
            copia.Trabajadores.ToDictionary(id => id, _ => Guid.NewGuid())]);
        typeof(DescargaFormularioCentroTec).GetProperty(nameof(DescargaFormularioCentroTec.Generaciones))!
            .SetValue(descarga, new[] { Guid.NewGuid() });
        return descarga;
    }
}
