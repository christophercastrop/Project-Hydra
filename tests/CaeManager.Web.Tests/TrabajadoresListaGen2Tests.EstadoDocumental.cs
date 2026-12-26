using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculosParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Documentos.Components;
using CaeManager.Web.Features.Trabajadores.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Listado de Trabajadores, «propuesta completa»: el motivo bajo la pastilla de «Estado documental» con su
/// desglose corregible, la columna «Registrados vigentes» y el filtro «Centro».
///
/// <para>
/// Lo que estos tests NO observan: que el clic en una incidencia no abra además la vista rápida de la fila.
/// Ese clic de fila lo atiende <c>atajos-lista.js</c>, que bUnit no ejecuta; aquí solo se fija que el botón
/// vive en una fila de detalle independiente sin <c>fila-pulsable</c>; el clic real se fija en E2E.
/// </para>
/// </summary>
public partial class TrabajadoresListaGen2Tests
{
    private static IncidenciaDocumentalDto IncidenciaDe(string tipo, EstadoDocumento estado, int? diasHastaVencer = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), tipo, estado,
            diasHastaVencer is { } dias ? DiaDeNegocio.Hoy().AddDays(dias) : null);

    private static Fila ConDesglose(Fila fila, int registrados, int vigentes, params IncidenciaDocumentalDto[] incidencias) =>
        fila with
        {
            Dto = fila.Dto with { Incidencias = incidencias, DocumentosRegistrados = registrados, DocumentosVigentes = vigentes }
        };

    private static AngleSharp.Dom.IElement CeldaDeEstado(IRenderedComponent<Trabajadores> cut, int fila = 0) =>
        FilasDeDatos(cut)[fila].QuerySelector(".col-estado")!;

    private static async Task<AngleSharp.Dom.IElement> AbrirIncidenciasAsync(IRenderedComponent<Trabajadores> cut, int fila = 0)
    {
        var propietario = FilasDeDatos(cut)[fila];
        var chevron = propietario.QuerySelector(".boton-expandir-fila")!;
        if (chevron.GetAttribute("aria-expanded") != "true") await chevron.ClickAsync();
        var detalle = FilasDeDatos(cut)[fila].QuerySelector(".tarjeta-fila-acordeon-contenido")!;
        return detalle;
    }

    /// <summary>Las consultas que hace el formulario de corrección al montarse, que el doble de la lista no conoce.</summary>
    private void ConFormularioDeCorreccion(MediatorFalso mediador)
    {
        this.ConServiciosDelFormularioDeDocumento();
        mediador.Retener = peticion => peticion switch
        {
            ObtenerDocumentoPorIdQuery => Task.FromResult<object>(null!),
            ObtenerTrabajadoresParaSelectorQuery => Task.FromResult<object>((IReadOnlyList<TrabajadorSelectorDto>)[]),
            ObtenerVehiculosParaSelectorQuery => Task.FromResult<object>((IReadOnlyList<VehiculoSelectorDto>)[]),
            ObtenerTiposDocumentoQuery => Task.FromResult<object>((IReadOnlyList<TipoDocumentoListaDto>)[]),
            _ => null
        };
    }

    // --- Estado documental: pastilla y motivo --------------------------------------------------

    [Fact]
    public async Task La_franja_ofrece_Pendiente_y_filtra_los_faltantes_sin_incluirlos_en_Sin_incidencias()
    {
        // ObtenerTrabajadoresQuery entrega el estado ya combinado con lo exigido sin documento (Pendiente).
        var faltante = Trabajador("Ana", "Falta", estado: EstadoDocumento.Faltante);
        faltante = faltante with { Dto = faltante.Dto with { DocumentosFaltantes = ["Aptitud médica"] } };
        var mediador = new MediatorFalso { Almacen = { faltante, Trabajador("Bea", "Completa", estado: EstadoDocumento.Vigente) } };
        var cut = Renderizar(mediador);

        cut.Find("button[data-estado=Faltante] .franja-estado-recuento").TextContent.Should().Be("1");
        cut.Find("button[data-estado='Vigente,SinCaducidad'] .franja-estado-recuento").TextContent.Should().Be("1");
        await AlternarEnLaFranja(cut, "Pendiente");
        UltimaConsulta(mediador).EstadoDocumental.Should().Be(nameof(EstadoDocumento.Faltante));
        Columna(cut, 0).Should().Equal("Falta");
        CeldaDeEstado(cut).QuerySelector(".badge")!.TextContent.Trim().Should().Be("Pendiente");

        await AlternarEnLaFranja(cut, "Pendiente");
        await AlternarEnLaFranja(cut, "Sin incidencias");
        Columna(cut, 0).Should().Equal("Completa");
    }

    [Fact]
    public void Con_una_incidencia_el_motivo_bajo_la_pastilla_dice_el_documento_que_la_causa()
    {
        var javier = ConDesglose(Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Urgente), 6, 6,
            IncidenciaDe("Formación Art. 19", EstadoDocumento.Urgente, 5));
        var cut = Renderizar(new MediatorFalso { Almacen = { javier } });

        var celda = CeldaDeEstado(cut);
        celda.QuerySelector(".badge")!.TextContent.Trim().Should().Be("Por vencer", "la pastilla se pinta siempre");
        celda.QuerySelector(".estado-fila-motivo")!.TextContent.Trim()
            .Should().Be("Formación Art. 19 · Caduca en 5 días");
    }

    [Fact]
    public void Quien_no_tiene_un_documento_exigido_nunca_se_pinta_sin_incidencias_y_el_motivo_dice_cual_falta()
    {
        // Los documentos registrados están al día, pero un Centro exige un Tipo del que no hay ninguno: la consulta
        // entrega la fila ya como Pendiente (SeveridadEstadoDocumento.ConFaltantes) y la página la pinta tal cual.
        var javier = Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Faltante);
        javier = javier with { Dto = javier.Dto with { DocumentosFaltantes = ["Formación Art. 19", "Aptitud médica"] } };
        var cut = Renderizar(new MediatorFalso { Almacen = { javier } });

        var celda = CeldaDeEstado(cut);
        celda.TextContent.Should().NotContain("Sin incidencias");
        celda.QuerySelector(".badge")!.TextContent.Trim().Should().Be("Pendiente");
        celda.QuerySelector(".estado-fila-motivo")!.TextContent.Trim()
            .Should().Be("Falta: Formación Art. 19, Aptitud médica");
        FilasDeDatos(cut)[0].ClassList.Should().Contain("fila-tintada-peligro", "lo exigido sin documento tiñe la fila como cualquier otro pendiente");
    }

    [Fact]
    public void Un_vencido_que_ningun_Centro_marca_obligatorio_se_rotula_Vencido_pero_en_el_tono_de_aviso()
    {
        // Decisión del 2026-10-23: lo que no bloquea el acceso no se pinta en rojo. La consulta marca VencidoSinBloqueo.
        var javier = ConDesglose(Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Vencido), 3, 2,
            IncidenciaDe("Contrato", EstadoDocumento.Vencido, -3));
        javier = javier with { Dto = javier.Dto with { VencidoSinBloqueo = true } };
        var cut = Renderizar(new MediatorFalso { Almacen = { javier } });

        var badge = CeldaDeEstado(cut).QuerySelector(".badge")!;
        badge.TextContent.Trim().Should().Be("Vencido");
        badge.ClassList.Should().Contain("badge-advertencia").And.NotContain("badge-peligro");
        FilasDeDatos(cut)[0].ClassList.Should().Contain("fila-tintada-aviso").And.NotContain("fila-tintada-peligro");
    }

    [Fact]
    public void Un_vencido_obligatorio_sigue_en_rojo()
    {
        var javier = ConDesglose(Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Vencido), 3, 2,
            IncidenciaDe("Contrato", EstadoDocumento.Vencido, -3));
        var cut = Renderizar(new MediatorFalso { Almacen = { javier } });

        CeldaDeEstado(cut).QuerySelector(".badge")!.ClassList.Should().NotContain("badge-advertencia");
        FilasDeDatos(cut)[0].ClassList.Should().Contain("fila-tintada-peligro");
    }

    [Fact]
    public void Con_muchos_tipos_exigidos_sin_documento_el_motivo_nombra_tres_y_resume_el_resto()
    {
        var javier = Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Vigente);
        javier = javier with { Dto = javier.Dto with { DocumentosFaltantes = ["A", "B", "C", "D", "E"] } };
        var cut = Renderizar(new MediatorFalso { Almacen = { javier } });

        CeldaDeEstado(cut).QuerySelector(".estado-fila-motivo")!.TextContent.Trim().Should().Be("Falta: A, B, C y 2 más");
    }

    [Fact]
    public void Con_un_vencido_y_un_exigido_sin_documento_manda_el_vencido_y_el_motivo_dice_ambos()
    {
        var javier = ConDesglose(Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Vencido), 3, 2,
            IncidenciaDe("Contrato", EstadoDocumento.Vencido, -3));
        javier = javier with { Dto = javier.Dto with { DocumentosFaltantes = ["Aptitud médica"] } };
        var cut = Renderizar(new MediatorFalso { Almacen = { javier } });

        var celda = CeldaDeEstado(cut);
        celda.QuerySelector(".badge")!.TextContent.Trim().Should().Be("Vencido");
        celda.QuerySelector(".estado-fila-motivo")!.TextContent.Trim().Should().Be("Contrato · Falta: Aptitud médica");
    }

    [Fact]
    public void Sin_nada_exigido_pendiente_la_fila_sigue_sin_incidencias()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Vigente) } });

        var celda = CeldaDeEstado(cut);
        celda.TextContent.Should().Contain("Sin incidencias");
        celda.QuerySelector(".estado-fila-motivo").Should().BeNull();
    }

    [Fact]
    public async Task Con_varias_incidencias_el_motivo_las_cuenta_por_clase_y_el_desglose_lleva_una_linea_por_documento()
    {
        var javier = ConDesglose(Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Vencido), 10, 7,
            IncidenciaDe("Aptitud médica", EstadoDocumento.Vencido, -12),
            IncidenciaDe("Contrato", EstadoDocumento.Vencido, -3),
            IncidenciaDe("Formación Art. 19", EstadoDocumento.Proximo, 25),
            IncidenciaDe("Entrega de EPI", EstadoDocumento.SinConfirmar));
        var cut = Renderizar(new MediatorFalso { Almacen = { javier } });

        var celda = CeldaDeEstado(cut);
        celda.QuerySelector(".badge")!.TextContent.Trim().Should().Be("Vencido");
        celda.QuerySelector(".estado-fila-motivo")!.TextContent.Trim()
            .Should().Be("2 vencidos · 1 por vencer · 1 sin confirmar");
        (await AbrirIncidenciasAsync(cut)).QuerySelectorAll("li.documento-pendiente-trabajador .documento-pendiente-nombre").Select(e => e.TextContent.Trim())
            .Should().Equal("Aptitud médica", "Contrato", "Formación Art. 19", "Entrega de EPI");
    }

    [Fact]
    public async Task Las_filas_con_incidencias_no_comparten_claves_aunque_haya_varias_en_la_pagina()
    {
        // Dos filas con desglose a la vez: un @key repetido entre hermanos tumba el circuito («wrong pooled»).
        var ana = ConDesglose(Trabajador("Ana", "Alonso", estado: EstadoDocumento.Vencido), 2, 0,
            IncidenciaDe("Aptitud médica", EstadoDocumento.Vencido, -1), IncidenciaDe("Contrato", EstadoDocumento.Vencido, -2));
        var bea = ConDesglose(Trabajador("Bea", "Moreno", estado: EstadoDocumento.Vencido), 2, 0,
            IncidenciaDe("Aptitud médica", EstadoDocumento.Vencido, -1), IncidenciaDe("Contrato", EstadoDocumento.Vencido, -2));

        var cut = Renderizar(new MediatorFalso { Almacen = { ana, bea } });

        FilasDeDatos(cut).Should().HaveCount(2);
        await cut.Find("button[data-keytip=E]").ClickAsync();
        cut.FindAll(".tarjeta-fila-acordeon-contenido button.documento-pendiente-gestionar").Should().HaveCount(4);
    }

    [Fact]
    public async Task Quien_solo_consulta_ve_el_desglose_sin_botones()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        var javier = ConDesglose(Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Vencido), 3, 1,
            IncidenciaDe("Aptitud médica", EstadoDocumento.Vencido, -12),
            IncidenciaDe("Entrega de EPI", EstadoDocumento.SinConfirmar));
        var cut = Renderizar(new MediatorFalso { Almacen = { javier } });

        var celda = CeldaDeEstado(cut);
        celda.QuerySelector(".estado-fila-motivo")!.TextContent.Trim().Should().Be("1 vencido · 1 sin confirmar",
            "control positivo: el motivo se ve igual");
        var desglose = await AbrirIncidenciasAsync(cut);
        desglose.QuerySelectorAll("li.documento-pendiente-trabajador").Should().HaveCount(2, "control positivo: el desglose se sigue viendo");
        desglose.QuerySelectorAll("button").Should().BeEmpty("no se ofrece un formulario que el comando va a denegar");
    }

    [Fact]
    public async Task Pulsar_una_incidencia_abre_la_correccion_de_ese_documento_sin_recargar_la_lista()
    {
        var vencida = IncidenciaDe("Aptitud médica", EstadoDocumento.Vencido, -12);
        var urgente = IncidenciaDe("Formación Art. 19", EstadoDocumento.Urgente, 5);
        var javier = ConDesglose(Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Vencido), 4, 3, vencida, urgente);
        var mediador = new MediatorFalso { Almacen = { javier } };
        ConFormularioDeCorreccion(mediador);
        var cut = Renderizar(mediador);
        var consultasDeListaAntes = mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Count();
        var botones = (await AbrirIncidenciasAsync(cut)).QuerySelectorAll("button.documento-pendiente-gestionar");
        botones.Should().HaveCount(2);
        var boton = botones[1];
        boton.Closest(".tarjeta-fila-acordeon-contenido")!.ClassList.Should().NotContain("fila-pulsable",
            "el detalle no es otra fila de propietario");

        await boton.ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<ObtenerDocumentoPorIdQuery>().Should().ContainSingle()
            .Which.Id.Should().Be(urgente.DocumentoId, "se corrige el documento de la línea pulsada, no el primero");
        mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Should().HaveCount(consultasDeListaAntes, "pulsar no recarga");
        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().BeNull("ni abre la vista rápida de la fila");
    }

    [Fact]
    public async Task Tras_corregir_se_vuelve_a_pedir_la_misma_pagina_y_la_seleccion_se_conserva()
    {
        var mediador = new MediatorFalso { Almacen = { Trabajador("Bea", "Alonso"), Trabajador("Ana", "Moreno") } };
        var cut = Renderizar(mediador, "trabajadores?estado=Vigente");
        await AlternarSeleccionMultiple(cut);
        await cut.Find(".lista-filas-acordeon input[aria-label='Seleccionar a Bea Alonso']").ChangeAsync(new ChangeEventArgs { Value = true });
        var antes = UltimaConsulta(mediador);
        var consultasDeListaAntes = mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Count();

        var correccion = cut.FindComponent<CorreccionIncidenciaDocumental>();
        await cut.InvokeAsync(() => correccion.Instance.OnCorregida.InvokeAsync());

        mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Should().HaveCount(consultasDeListaAntes + 1,
            "el estado y el desglose de la fila cambian al corregir: la página se relee en sitio");
        UltimaConsulta(mediador).Should().Be(antes, "con los mismos filtros, orden y página");
        cut.WaitForAssertion(() =>
            cut.Find(".lista-filas-acordeon input[aria-label='Seleccionar a Bea Alonso']").HasAttribute("checked").Should().BeTrue(
                "corregir un documento no es cambiar de lista: lo marcado sigue marcado"));
        cut.Find(".barra-acciones-lote-cantidad").TextContent.Trim().Should().Be("1 seleccionado en esta página");
    }

    [Fact]
    public async Task Una_recarga_que_no_viene_de_corregir_sigue_soltando_la_seleccion()
    {
        // Control del anterior: conservar la selección es solo de la recarga tras corregir.
        var mediador = new MediatorFalso { Almacen = { Trabajador("Bea", "Alonso"), Trabajador("Ana", "Moreno") } };
        var cut = Renderizar(mediador);
        await AlternarSeleccionMultiple(cut);
        await cut.Find(".lista-filas-acordeon input[aria-label='Seleccionar a Bea Alonso']").ChangeAsync(new ChangeEventArgs { Value = true });
        cut.Find(".barra-acciones-lote-cantidad").TextContent.Trim().Should().Be("1 seleccionado en esta página");

        await ElegirEnLaPastilla(cut, "Empresa", "Montajes Ebro S.L.");

        cut.WaitForAssertion(() => cut.FindAll(".barra-acciones-lote").Should().BeEmpty());
    }

    /// <summary>
    /// Conservar la selección vale para el refresco tras corregir y para nada más: una recarga posterior que
    /// repite la misma pregunta sin venir de una corrección (aquí, la del alta de otro Trabajador) la suelta,
    /// como la soltaba antes de que existiera la corrección en sitio.
    /// </summary>
    [Fact]
    public async Task La_seleccion_conservada_tras_corregir_no_sobrevive_a_una_recarga_posterior_con_la_misma_pregunta()
    {
        var mediador = new MediatorFalso { Almacen = { Trabajador("Bea", "Alonso"), Trabajador("Ana", "Moreno") } };
        var cut = Renderizar(mediador);
        await AlternarSeleccionMultiple(cut);
        await cut.Find(".lista-filas-acordeon input[aria-label='Seleccionar a Bea Alonso']").ChangeAsync(new ChangeEventArgs { Value = true });
        var pregunta = UltimaConsulta(mediador);

        var correccion = cut.FindComponent<CorreccionIncidenciaDocumental>();
        await cut.InvokeAsync(() => correccion.Instance.OnCorregida.InvokeAsync());
        cut.WaitForAssertion(() =>
            cut.Find(".lista-filas-acordeon input[aria-label='Seleccionar a Bea Alonso']").HasAttribute("checked").Should().BeTrue(
                "control positivo: la recarga tras corregir conserva lo marcado"));
        var consultasTrasCorregir = ConsultasDeLista(mediador);

        // Segunda recarga, con la misma pregunta, que no viene de una corrección: el alta de otro Trabajador.
        await AbrirAltaAsync(cut);
        await SelectorDeEmpleadorDelAlta(cut).Find("select").ChangeAsync(new ChangeEventArgs { Value = EmpresaDexter.ToString() });
        await EscribirDatosCompletosDelAltaAsync(cut);
        await GuardarAlta(cut).ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<CrearTrabajadorCommand>().Should().ContainSingle("control: el alta se guardó");
        ConsultasDeLista(mediador).Should().BeGreaterThan(consultasTrasCorregir, "control: el alta recargó la lista");
        UltimaConsulta(mediador).Should().Be(pregunta, "control: con la misma pregunta que el refresco tras corregir");
        cut.WaitForAssertion(() => cut.FindAll(".barra-acciones-lote").Should().BeEmpty(
            "una recarga que no viene de corregir limpia la selección aunque repita la pregunta"));
        cut.Find(".lista-filas-acordeon input[aria-label='Seleccionar a Bea Alonso']").HasAttribute("checked").Should().BeFalse();
    }

    /// <summary>
    /// Si la corrección saca la fila corregida del filtro activo, el total cambia y la página se recarga con él:
    /// esa recarga es el mismo refresco, y lo marcado en las demás filas sigue marcado.
    /// </summary>
    [Fact]
    public async Task Tras_corregir_la_seleccion_se_conserva_aunque_la_fila_corregida_salga_del_filtro_y_cambie_el_total()
    {
        var bea = Trabajador("Bea", "Alonso", estado: EstadoDocumento.Vencido);
        var mediador = new MediatorFalso { Almacen = { bea, Trabajador("Ana", "Moreno", estado: EstadoDocumento.Vencido) } };
        var cut = Renderizar(mediador, "trabajadores?estado=Vencido");
        FilasDeDatos(cut).Should().HaveCount(2, "punto de partida: las dos filas están en el filtro");
        await AlternarSeleccionMultiple(cut);
        await cut.Find(".lista-filas-acordeon input[aria-label='Seleccionar a Ana Moreno']").ChangeAsync(new ChangeEventArgs { Value = true });
        var pregunta = UltimaConsulta(mediador);
        var consultasAntes = ConsultasDeLista(mediador);

        // Lo que deja la corrección: el documento vencido de Bea se renovó y Bea ya no está «Vencido».
        mediador.Almacen[mediador.Almacen.FindIndex(f => f.Dto.Id == bea.Dto.Id)] =
            bea with { Dto = bea.Dto with { EstadoDocumental = EstadoDocumento.Vigente } };
        var correccion = cut.FindComponent<CorreccionIncidenciaDocumental>();
        await cut.InvokeAsync(() => correccion.Instance.OnCorregida.InvokeAsync());

        cut.WaitForAssertion(() => FilasDeDatos(cut).Should().ContainSingle("Bea salió del filtro"));
        mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Skip(consultasAntes).Should().HaveCount(1,
            "la tabla nativa pide una página, aunque cambie el total")
            .And.OnlyContain(q => q == pregunta);
        cut.Find(".lista-filas-acordeon input[aria-label='Seleccionar a Ana Moreno']").HasAttribute("checked").Should().BeTrue(
            "el refresco conserva la selección de quien sigue en la página");
        cut.Find(".barra-acciones-lote-cantidad").TextContent.Trim().Should().Be("1 seleccionado en esta página");
    }

    /// <summary>
    /// La fila que se refresca en sitio tras guardar en la vista rápida (consulta por id, ver
    /// TrabajadoresListaGen2Tests.FilaSeRefresca.cs) pide también el desglose y pinta el que vuelve: no pierde
    /// el motivo ni «Registrados vigentes».
    /// </summary>
    [Fact]
    public async Task La_fila_refrescada_tras_guardar_en_la_vista_rapida_conserva_el_motivo_y_los_registrados_vigentes()
    {
        var javier = ConDesglose(Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Vencido), 4, 2,
            IncidenciaDe("Aptitud médica", EstadoDocumento.Vencido, -12),
            IncidenciaDe("Entrega de EPI", EstadoDocumento.SinConfirmar));
        var mediador = new MediatorFalso { Almacen = { javier, Trabajador("Zoe", "Zamora") } };
        var cut = Renderizar(mediador);
        TextoDelNombre(FilasDeDatos(cut)[0]).Should().Be("Javier Salas Moreno", "punto de partida: es la primera fila");
        CeldaDeEstado(cut).QuerySelector(".estado-fila-motivo")!.TextContent.Trim()
            .Should().Be("1 vencido · 1 sin confirmar", "punto de partida");

        // Lo que deja el guardado: el vencido se renovó y queda solo el sin confirmar.
        var indice = mediador.Almacen.FindIndex(f => f.Dto.Id == javier.Dto.Id);
        mediador.Almacen[indice] = ConDesglose(
            javier with { Dto = javier.Dto with { EstadoDocumental = EstadoDocumento.SinConfirmar } }, 4, 3,
            IncidenciaDe("Entrega de EPI", EstadoDocumento.SinConfirmar));
        await AvisarGuardadoAsync(cut, EntidadWorkspace.Trabajador, javier.Dto.Id);

        cut.WaitForAssertion(() => CeldaDeEstado(cut).QuerySelector(".estado-fila-motivo")!.TextContent.Trim()
            .Should().Be("Entrega de EPI", "la fila refrescada pinta el motivo que vuelve"));
        CeldaDeEstado(cut).QuerySelector(".badge")!.TextContent.Trim().Should().Be("Sin confirmar");
        FilasDeDatos(cut)[0].QuerySelector(".celda-registrados-vigentes")!.TextContent.Trim().Should().Be("3/4");
        UltimaConsulta(mediador).TrabajadorId.Should().Be(javier.Dto.Id, "control: fue la consulta por id, no una recarga de página");
        UltimaConsulta(mediador).ConDesgloseDocumental.Should().BeTrue("sin pedirlo, la fila refrescada volvería sin motivo ni fracción");
    }

    // --- Registrados vigentes -----------------------------------------------------------------

    [Fact]
    public void La_tabla_de_la_maqueta_conserva_la_columna_de_registrados_vigentes()
    {
        var conDocumentos = ConDesglose(Trabajador("Ana", "Alonso", estado: EstadoDocumento.Vencido), 10, 8,
            IncidenciaDe("Aptitud médica", EstadoDocumento.Vencido, -1), IncidenciaDe("Contrato", EstadoDocumento.Vencido, -2));
        var sinDocumentos = Trabajador("Bea", "Moreno", estado: null);
        var cut = Renderizar(new MediatorFalso { Almacen = { conDocumentos, sinDocumentos } });

        FilasDeDatos(cut).Should().HaveCount(2);
        cut.FindAll(".lista-filas-acordeon .col-registrados-vigentes").Should().HaveCount(2);
        cut.FindAll(".cabecera-columnas-trabajadores > .col-registrados-vigentes").Should().ContainSingle();
        cut.FindAll(".cabecera-columnas-trabajadores > span").Select(th => th.TextContent.Trim())
            .Should().Equal("", "Trabajador", "Empresa", "Registrados vigentes", "Estado documental", "");
    }

    /// <summary>
    /// Revisión 1:1 (2026-10-21): quien tenía «Falta: Documento de identidad» se leía 4/4 o 5/5, porque el
    /// denominador solo contaba lo registrado. Lo exigido sin documento también se espera: 4 vigentes de 5.
    /// </summary>
    [Fact]
    public void La_cifra_de_registrados_vigentes_cuenta_lo_exigido_sin_documento_en_el_denominador()
    {
        var javier = ConDesglose(Trabajador("Javier", "Salas Moreno", estado: EstadoDocumento.Faltante), 4, 4);
        javier = javier with { Dto = javier.Dto with { DocumentosFaltantes = ["Documento de identidad"] } };
        var cut = Renderizar(new MediatorFalso { Almacen = { javier } });

        FilasDeDatos(cut)[0].QuerySelector(".celda-registrados-vigentes")!.TextContent.Trim().Should().Be("4/5");
        CeldaDeEstado(cut).QuerySelector(".badge")!.TextContent.Trim().Should().Be("Pendiente");
    }

    // --- Filtro «Centro» ----------------------------------------------------------------------

    private static readonly Guid CentroNorte = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid CentroSur = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static MediatorFalso ConCentros(MediatorFalso mediador)
    {
        mediador.Centros.Add(new CentroSelectorDto(CentroNorte, "Planta Norte", "Refrielectric S.A.", "Montajes Ebro S.L."));
        mediador.Centros.Add(new CentroSelectorDto(CentroSur, "Planta Sur", "Dexter Industrial S.A.", "Montajes Ebro S.L."));
        return mediador;
    }

    [Fact]
    public async Task La_pastilla_Centro_ofrece_los_centros_visibles_con_su_cliente_y_al_elegir_uno_filtra_y_lo_lleva_a_la_URL()
    {
        var mediador = ConCentros(new MediatorFalso { Almacen = { Trabajador("Bea", "Alonso") } });
        var cut = Renderizar(mediador);
        UltimaConsulta(mediador).CentroId.Should().BeNull("punto de partida: sin filtro");

        (await OpcionesDeLaPastilla(cut, "Centro")).Should().Equal(
            "Todos", "Planta Norte (Refrielectric S.A.)", "Planta Sur (Dexter Industrial S.A.)");
        await cut.FindAll(".barra-filtros-pastillas [role=menuitemradio]")
            .Single(i => i.TextContent.Trim() == "Planta Sur (Dexter Industrial S.A.)").ClickAsync(new MouseEventArgs());

        UltimaConsulta(mediador).CentroId.Should().Be(CentroSur);
        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain($"centro={CentroSur}");
        cut.WaitForAssertion(() => TextosDeLosChips(cut).Should().Equal("Planta Sur"));
    }

    [Fact]
    public void El_centro_de_la_URL_llega_a_la_consulta_y_se_ve_como_chip()
    {
        var mediador = ConCentros(new MediatorFalso { Almacen = { Trabajador("Bea", "Alonso") } });

        var cut = Renderizar(mediador, $"trabajadores?centro={CentroNorte}");

        UltimaConsulta(mediador).CentroId.Should().Be(CentroNorte);
        TextosDeLosChips(cut).Should().Equal("Planta Norte");
    }

    [Fact]
    public void Un_centro_de_la_URL_que_no_es_un_identificador_no_filtra()
    {
        var mediador = ConCentros(new MediatorFalso { Almacen = { Trabajador("Bea", "Alonso") } });

        var cut = Renderizar(mediador, "trabajadores?centro=no-es-un-guid");

        UltimaConsulta(mediador).CentroId.Should().BeNull();
        TextosDeLosChips(cut).Should().BeEmpty();
    }

    [Fact]
    public async Task Quitar_el_chip_del_centro_lo_quita_de_la_consulta_y_de_la_URL()
    {
        var mediador = ConCentros(new MediatorFalso { Almacen = { Trabajador("Bea", "Alonso") } });
        var cut = Renderizar(mediador, $"trabajadores?centro={CentroNorte}");
        UltimaConsulta(mediador).CentroId.Should().Be(CentroNorte, "control: el centro de la URL filtra");

        await cut.Find(".barra-filtros-pastillas .chip-filtro button").ClickAsync(new MouseEventArgs());

        UltimaConsulta(mediador).CentroId.Should().BeNull();
        Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain("centro=");
        cut.WaitForAssertion(() => TextosDeLosChips(cut).Should().BeEmpty());
    }

    [Fact]
    public async Task Limpiar_todo_quita_tambien_el_centro_de_la_URL()
    {
        var mediador = ConCentros(new MediatorFalso { Almacen = { Trabajador("Javier", "Salas Moreno") } });
        var cut = Renderizar(mediador, $"trabajadores?q=Salas&centro={CentroNorte}");
        cut.WaitForAssertion(() => TextosDeLosChips(cut).Should().Equal("Búsqueda: \"Salas\"", "Planta Norte"));
        UltimaConsulta(mediador).CentroId.Should().Be(CentroNorte, "control: el centro de la URL filtra");

        await cut.Find(".barra-filtros-pastillas .limpiar-filtros-barra").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain("centro=").And.NotContain("q=");
        UltimaConsulta(mediador).CentroId.Should().BeNull();
        cut.WaitForAssertion(() => cut.FindAll(".barra-filtros-pastillas .chip-filtro").Should().BeEmpty());
    }
}
