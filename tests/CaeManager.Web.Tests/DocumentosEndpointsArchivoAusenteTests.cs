using CaeManager.Domain.Plantillas;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Documentos;
using Microsoft.AspNetCore.DataProtection;
using CaeManager.Web.Features.Empresas;
using CaeManager.Application.Empresas.Queries.PaqueteDocumentalEmpresa;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Subcontratas.Queries.ObtenerEvidenciaVerificacionParaDescarga;
using CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Auditoria;
using CaeManager.Web.Features.Subcontratas;
using CaeManager.Web.Features.Visitas;
using System.Data.Common;
using System.Reflection;
using System.Text;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Features.Documentos;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests;

/// <summary>
/// Defecto B2 del piloto Outbound (2026-10-08). <c>GET /documentos/{id}/archivo</c> de un Documento
/// cuyo <c>ArchivoUrl</c> apunta a un fichero que ya no está en el almacén (siembra sin PDF, almacén
/// inconsistente) dejaba escapar el <see cref="FileNotFoundException"/> de
/// <c>IFileStorageService.AbrirAsync</c>: error 500, y en Development la página de excepción con la
/// clave del fichero. Ahora responde 404, como cuando el Documento no existe o no tiene adjunto.
///
/// <para>
/// <b>Qué observa y qué no.</b> Llama al manejador (<see cref="DocumentosEndpoints.ServirArchivoAsync"/>)
/// y ejecuta su <c>IResult</c> contra un <c>HttpContext</c>; no pasa por el routing ni por la
/// autorización (solo cookie de sesión). El almacén es un doble que
/// lanza lo mismo que <c>DiskFileStorageService.AbrirAsync</c> cuando el fichero falta: que el almacén
/// real lo lance así no lo prueba este test, lo dice su código.
/// </para>
/// </summary>
public class DocumentosEndpointsArchivoAusenteTests
{
    private const string ClaveDelFichero = "3f3e0000000000000000000000000001/a1b2c3d4.pdf";
    private static readonly Guid DocumentoId = Guid.Parse("0199c0de-0000-7000-8000-000000000001");

    [Fact]
    public async Task Un_fichero_que_falta_en_el_almacen_responde_404_sin_excepcion()
    {
        var contexto = Contexto();
        var registro = new RegistroDeAccesosEspia();
        var avisos = new FabricaDeRegistroEspia();

        var resultado = await DocumentosEndpoints.ServirArchivoAsync(
            DocumentoId, contexto, new MediatorFalso(Documento()), new AlmacenSinElFichero(), registro, avisos, CancellationToken.None);
        await resultado.ExecuteAsync(contexto);

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        LeerCuerpo(contexto).Should().NotContain(ClaveDelFichero, "la respuesta no revela dónde vive el fichero");
        registro.Accesos.Should().BeEmpty("DEC-36: no se registra un acceso que no entregó contenido");
        avisos.Entradas.Should().ContainSingle()
            .Which.Should().Match<(LogLevel Nivel, string Mensaje)>(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains(DocumentoId.ToString()));
        avisos.Entradas.Single().Mensaje.Should().NotContain(ClaveDelFichero);
    }

    /// <summary>Control positivo: con el fichero presente el mismo manejador lo sirve y registra el acceso.</summary>
    [Fact]
    public async Task Un_fichero_presente_se_sirve_y_registra_el_acceso()
    {
        var contexto = Contexto();
        var registro = new RegistroDeAccesosEspia();
        var avisos = new FabricaDeRegistroEspia();

        var resultado = await DocumentosEndpoints.ServirArchivoAsync(
            DocumentoId, contexto, new MediatorFalso(Documento()), new AlmacenConElFichero(), registro, avisos, CancellationToken.None);
        await resultado.ExecuteAsync(contexto);

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        LeerCuerpo(contexto).Should().Be(AlmacenConElFichero.Contenido);
        registro.Accesos.Should().Equal((DocumentoId, TipoAccesoDocumentoSensible.Apertura));
        avisos.Entradas.Should().BeEmpty();
    }

    /// <summary>
    /// Falla en cerrado (DEC-36, REC-208; revisión extensa 2026-10-23, Z2-2): si el acceso no
    /// queda registrado, el manejador no devuelve el fichero y cierra el flujo que ya abrió.
    /// </summary>
    [Theory]
    [InlineData(0, StatusCodes.Status403Forbidden)]
    [InlineData(2, StatusCodes.Status403Forbidden)]
    [InlineData(3, StatusCodes.Status403Forbidden)]
    [InlineData(1, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(4, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(5, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(6, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(7, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(8, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(9, StatusCodes.Status503ServiceUnavailable)]
    public async Task Si_el_registro_falla_responde_sin_contenido_y_cierra_el_flujo(int fallo, int codigo)
    {
        var contexto = Contexto();
        var paginasDeEstado = new StatusCodePagesFeature();
        contexto.Features.Set<IStatusCodePagesFeature>(paginasDeEstado);
        var almacen = new AlmacenConElFichero();

        var resultado = await DocumentosEndpoints.ServirArchivoAsync(
            DocumentoId, contexto, new MediatorFalso(Documento()), almacen, new RegistroQueNoRegistra(fallo),
            new FabricaDeRegistroEspia(), CancellationToken.None);
        await resultado.ExecuteAsync(contexto);

        contexto.Response.StatusCode.Should().Be(codigo);
        almacen.UltimoFlujo.Should().NotBeNull("control positivo: el fichero llegó a abrirse");
        almacen.UltimoFlujo!.CanRead.Should().BeFalse("el flujo se cierra antes de responder");
        LeerCuerpo(contexto).Should().BeEmpty("no sale ni un byte del documento");
        LeerCuerpo(contexto).Should().NotContain(AlmacenConElFichero.Contenido);
        contexto.Response.Headers.ContentDisposition.Should().BeEmpty();
        paginasDeEstado.Enabled.Should().BeFalse("la página /not-found no sustituye la respuesta vacía");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task Un_error_no_transitorio_o_cancelacion_se_propaga_sin_servir_el_fichero(int fallo)
    {
        var contexto = Contexto();
        var almacen = new AlmacenConElFichero();
        var servir = () => DocumentosEndpoints.ServirArchivoAsync(
            DocumentoId, contexto, new MediatorFalso(Documento()), almacen, new RegistroQueNoRegistra(fallo),
            new FabricaDeRegistroEspia(), CancellationToken.None);

        if (fallo == 11)
            await servir.Should().ThrowAsync<OperationCanceledException>();
        else
            await servir.Should().ThrowAsync<InvalidOperationException>();
        almacen.UltimoFlujo.Should().NotBeNull();
        almacen.UltimoFlujo!.CanRead.Should().BeFalse();
        LeerCuerpo(contexto).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Documento_sin_adjunto_sigue_respondiendo_404_sin_tocar_el_almacen()
    {
        var contexto = Contexto();
        var avisos = new FabricaDeRegistroEspia();

        var resultado = await DocumentosEndpoints.ServirArchivoAsync(
            DocumentoId, contexto, new MediatorFalso(Documento() with { ArchivoUrl = null }), new AlmacenQueNoSeToca(),
            new RegistroDeAccesosEspia(), avisos, CancellationToken.None);
        await resultado.ExecuteAsync(contexto);

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        avisos.Entradas.Should().BeEmpty("que un Documento no tenga adjunto no es una anomalía del almacén");
    }

    [Theory]
    [InlineData("evidencia", false)]
    [InlineData("evidencia", true)]
    [InlineData("auditoria", false)]
    [InlineData("auditoria", true)]
    [InlineData("visita", false)]
    [InlineData("visita", true)]
    public async Task Otros_caminos_conservan_200_y_404(string camino, bool ausente)
    {
        var contexto = Contexto();
        var almacen = new AlmacenConElFichero();
        var registro = new RegistroDeAccesosEspia();
        var avisos = new FabricaDeRegistroEspia();
        object? respuesta = camino switch
        {
            "evidencia" => ausente ? null : new EvidenciaParaDescargaDto("evidencia.pdf", ClaveDelFichero, Guid.NewGuid()),
            "auditoria" => ausente ? null : new RegistroAuditoriaDto(Guid.NewGuid(), "Documento", DocumentoId,
                "Modificado", null, DateTime.UtcNow, "{\"ArchivoUrl\":\"" + ClaveDelFichero + "\"}", null),
            _ => ausente
                ? Result.Fallo<PaqueteDocumentalDescargaDto>(CaeManager.Application.Visitas.Queries.ObtenerSolicitudAccesoCorreo.ObtenerSolicitudAccesoCorreoQueryHandler.NoEncontrada)
                : Result.Exito(new PaqueteDocumentalDescargaDto("visita.zip", Encoding.UTF8.GetBytes(AlmacenConElFichero.Contenido)))
        };
        var mediator = new MediatorFalso(respuesta);
        var resultado = await (camino switch
        {
            "evidencia" => SubcontratasEndpoints.ServirEvidenciaAsync(DocumentoId, contexto, mediator, almacen,
                registro, avisos, CancellationToken.None),
            "auditoria" => AuditoriaEndpoints.ServirArchivoAnteriorAsync(DocumentoId, contexto, mediator, almacen,
                registro, avisos, DispatchProxy.Create<IAlcanceDatosService, AlcanceTotalProxy>(), CancellationToken.None),
            _ => VisitasEndpoints.ServirPaqueteAsync(DocumentoId, contexto, mediator, avisos, CancellationToken.None)
        });
        await resultado.ExecuteAsync(contexto);
        contexto.Response.StatusCode.Should().Be(ausente ? 404 : 200);
        LeerCuerpo(contexto).Should().Be(ausente ? "" : AlmacenConElFichero.Contenido);
        if (camino != "visita") registro.Accesos.Should().HaveCount(ausente ? 0 : 1);
        avisos.Entradas.Should().BeEmpty();
    }

    public static IEnumerable<object[]> FallosDeOtrosCaminos()
    {
        foreach (var camino in new[] { "evidencia", "auditoria", "visita" })
            for (var fallo = 0; fallo < 12; fallo++)
                yield return [camino, fallo];
    }

    [Theory]
    [MemberData(nameof(FallosDeOtrosCaminos))]
    public async Task Otros_caminos_fallan_en_cerrado(string camino, int fallo)
    {
        var contexto = Contexto();
        var paginas = new StatusCodePagesFeature();
        contexto.Features.Set<IStatusCodePagesFeature>(paginas);
        var almacen = new AlmacenConElFichero();
        var avisos = new FabricaDeRegistroEspia();
        var registro = new RegistroQueNoRegistra(fallo);
        Exception causa;
        try
        {
            await registro.RegistrarSiSensibleAsync(DocumentoId, TipoAccesoDocumentoSensible.Apertura);
            throw new InvalidOperationException("El doble debe fallar.");
        }
        catch (Exception ex) { causa = ex; }
        var servir = () => camino switch
        {
            "evidencia" => SubcontratasEndpoints.ServirEvidenciaAsync(DocumentoId, contexto,
                new MediatorFalso(new EvidenciaParaDescargaDto("evidencia.pdf", ClaveDelFichero, Guid.NewGuid())),
                almacen, registro, avisos, CancellationToken.None),
            "auditoria" => AuditoriaEndpoints.ServirArchivoAnteriorAsync(DocumentoId, contexto,
                new MediatorFalso(new RegistroAuditoriaDto(Guid.NewGuid(), "Documento", DocumentoId,
                    "Modificado", null, DateTime.UtcNow, "{\"ArchivoUrl\":\"" + ClaveDelFichero + "\"}", null)),
                almacen, registro, avisos, DispatchProxy.Create<IAlcanceDatosService, AlcanceTotalProxy>(), CancellationToken.None),
            _ => VisitasEndpoints.ServirPaqueteAsync(DocumentoId, contexto, new MediatorFalso(causa),
                avisos, CancellationToken.None)
        };
        if (fallo >= 10)
        {
            if (fallo == 11) await servir.Should().ThrowAsync<OperationCanceledException>();
            else await servir.Should().ThrowAsync<InvalidOperationException>();
            avisos.Entradas.Should().BeEmpty();
        }
        else
        {
            var resultado = await servir();
            await resultado.ExecuteAsync(contexto);
            var codigo = fallo is 0 or 2 or 3 ? 403 : 503;
            contexto.Response.StatusCode.Should().Be(codigo);
            paginas.Enabled.Should().BeFalse();
            avisos.Entradas.Should().ContainSingle();
            avisos.Entradas[0].Nivel.Should().Be(codigo == 403 ? LogLevel.Warning : LogLevel.Error);
            avisos.Entradas[0].Mensaje.Should().Contain(DocumentoId.ToString()).And.NotContain(ClaveDelFichero);
            avisos.DebeLlevarSoloElDiagnosticoDe(causa);
        }
        LeerCuerpo(contexto).Should().BeEmpty();
        contexto.Response.Headers.ContentDisposition.Should().BeEmpty();
        if (camino != "visita")
        {
            almacen.UltimoFlujo.Should().NotBeNull();
            almacen.UltimoFlujo!.CanRead.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_42501_al_consultar_el_Documento_responde_403_antes_de_abrir(bool envuelto)
    {
        Exception causa = new FalloBaseDatos("42501", false);
        if (envuelto) causa = new DbUpdateException("texto que no se registra", causa);
        var contexto = Contexto();
        var paginas = new StatusCodePagesFeature();
        contexto.Features.Set<IStatusCodePagesFeature>(paginas);
        var registro = new RegistroDeAccesosEspia();
        var avisos = new FabricaDeRegistroEspia();
        var resultado = await DocumentosEndpoints.ServirArchivoAsync(DocumentoId, contexto,
            new MediatorFalso(causa), new AlmacenQueNoSeToca(), registro, avisos, CancellationToken.None);
        await resultado.ExecuteAsync(contexto);
        contexto.Response.StatusCode.Should().Be(403);
        LeerCuerpo(contexto).Should().BeEmpty();
        contexto.Response.Headers.ContentDisposition.Should().BeEmpty();
        paginas.Enabled.Should().BeFalse();
        registro.Accesos.Should().BeEmpty();
        avisos.Entradas.Should().ContainSingle().Which.Nivel.Should().Be(LogLevel.Warning);
        avisos.Entradas[0].Mensaje.Should().Contain(DocumentoId.ToString()).And.NotContain(ClaveDelFichero);
        avisos.DebeLlevarSoloElDiagnosticoDe(causa);
    }

    [Fact]
    public async Task Un_fallo_transitorio_al_consultar_el_Documento_se_propaga_sin_abrir()
    {
        var contexto = Contexto();
        var registro = new RegistroDeAccesosEspia();
        var avisos = new FabricaDeRegistroEspia();
        var servir = () => DocumentosEndpoints.ServirArchivoAsync(DocumentoId, contexto,
            new MediatorFalso(new TimeoutException()), new AlmacenQueNoSeToca(), registro, avisos, CancellationToken.None);

        await servir.Should().ThrowAsync<TimeoutException>("antes de abrir solo se traduce el contexto que ya no autoriza");
        registro.Accesos.Should().BeEmpty();
        avisos.Entradas.Should().BeEmpty();
    }

    [Theory]
    [InlineData("evidencia")]
    [InlineData("auditoria")]
    public async Task Un_archivo_ausente_responde_404_sin_contenido_y_avisa_sin_revelar_la_clave(string camino)
    {
        var contexto = Contexto();
        var registro = new RegistroDeAccesosEspia();
        var avisos = new FabricaDeRegistroEspia();
        // En Auditoría el Id de la ruta es el del Registro de Auditoría y el aviso lleva el del Documento.
        var idDeLaRuta = Guid.Parse("0199c0de-0000-7000-8000-0000000000aa");
        var resultado = await (camino == "evidencia"
            ? SubcontratasEndpoints.ServirEvidenciaAsync(DocumentoId, contexto,
                new MediatorFalso(new EvidenciaParaDescargaDto("evidencia.pdf", ClaveDelFichero, Guid.NewGuid())),
                new AlmacenSinElFichero(), registro, avisos, CancellationToken.None)
            : AuditoriaEndpoints.ServirArchivoAnteriorAsync(idDeLaRuta, contexto,
                new MediatorFalso(new RegistroAuditoriaDto(idDeLaRuta, "Documento", DocumentoId,
                    "Modificado", null, DateTime.UtcNow, "{\"ArchivoUrl\":\"" + ClaveDelFichero + "\"}", null)),
                new AlmacenSinElFichero(), registro, avisos, DispatchProxy.Create<IAlcanceDatosService, AlcanceTotalProxy>(), CancellationToken.None));
        await resultado.ExecuteAsync(contexto);

        contexto.Response.StatusCode.Should().Be(404);
        LeerCuerpo(contexto).Should().BeEmpty();
        contexto.Response.Headers.ContentDisposition.Should().BeEmpty();
        registro.Accesos.Should().BeEmpty();
        avisos.Entradas.Should().ContainSingle().Which.Nivel.Should().Be(LogLevel.Warning);
        avisos.Entradas[0].Mensaje.Should().Contain(DocumentoId.ToString())
            .And.NotContain(idDeLaRuta.ToString()).And.NotContain(ClaveDelFichero);
        avisos.Excepciones.Should().ContainSingle().Which.Should().BeNull();
    }

    [Theory]
    [InlineData("evidencia")]
    [InlineData("auditoria")]
    public async Task Una_FileNotFoundException_del_registro_de_lectura_no_se_convierte_en_404(string camino)
    {
        var contexto = Contexto();
        var avisos = new FabricaDeRegistroEspia();
        var registro = new RegistroQueLanzaFicheroNoEncontrado();
        var servir = () => camino == "evidencia"
            ? SubcontratasEndpoints.ServirEvidenciaAsync(DocumentoId, contexto,
                new MediatorFalso(new EvidenciaParaDescargaDto("evidencia.pdf", ClaveDelFichero, Guid.NewGuid())),
                new AlmacenConElFichero(), registro, avisos, CancellationToken.None)
            : AuditoriaEndpoints.ServirArchivoAnteriorAsync(DocumentoId, contexto,
                new MediatorFalso(new RegistroAuditoriaDto(Guid.NewGuid(), "Documento", DocumentoId,
                    "Modificado", null, DateTime.UtcNow, "{\"ArchivoUrl\":\"" + ClaveDelFichero + "\"}", null)),
                new AlmacenConElFichero(), registro, avisos, DispatchProxy.Create<IAlcanceDatosService, AlcanceTotalProxy>(), CancellationToken.None);

        await servir.Should().ThrowAsync<FileNotFoundException>();
        avisos.Entradas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, 403)]
    [InlineData(false, 409)]
    public async Task La_Visita_conserva_el_403_y_el_409_con_texto(bool rolSinDescarga, int codigo)
    {
        var contexto = Contexto();
        var error = rolSinDescarga
            ? ObtenerPaqueteDocumentalVisitaQueryHandler.RolSinDescarga
            : CaeManager.Application.Visitas.Queries.ObtenerSolicitudAccesoCorreo.ObtenerSolicitudAccesoCorreoQueryHandler.VisitaCancelada;
        var avisos = new FabricaDeRegistroEspia();
        var resultado = await VisitasEndpoints.ServirPaqueteAsync(DocumentoId, contexto,
            new MediatorFalso(Result.Fallo<PaqueteDocumentalDescargaDto>(error)), avisos, CancellationToken.None);
        await resultado.ExecuteAsync(contexto);

        contexto.Response.StatusCode.Should().Be(codigo);
        LeerCuerpo(contexto).Should().Be(error.Mensaje);
        contexto.Response.Headers.ContentDisposition.Should().BeEmpty();
        avisos.Entradas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Auditoria_no_abre_el_almacen_si_el_registro_es_ajeno_o_el_Documento_esta_fuera_del_ambito(bool otroTenant)
    {
        var contexto = Contexto();
        var registro = new RegistroDeAccesosEspia();
        var respuesta = otroTenant ? null : new RegistroAuditoriaDto(Guid.NewGuid(), "Documento", DocumentoId,
            "Modificado", null, DateTime.UtcNow, "{\"ArchivoUrl\":\"" + ClaveDelFichero + "\"}", null);
        var mediator = new MediatorFalso(respuesta);

        var resultado = await AuditoriaEndpoints.ServirArchivoAnteriorAsync(DocumentoId, contexto, mediator,
            new AlmacenQueNoSeToca(), registro, new FabricaDeRegistroEspia(),
            DispatchProxy.Create<IAlcanceDatosService, AlcanceRestringidoProxy>(), CancellationToken.None);
        await resultado.ExecuteAsync(contexto);

        contexto.Response.StatusCode.Should().Be(404);
        registro.Accesos.Should().BeEmpty();
        mediator.DocumentosConsultados.Should().Equal(otroTenant ? [] : new[] { DocumentoId });
    }

    [Fact]
    public async Task Auditoria_con_ambito_restringido_abre_el_historico_solo_si_el_Documento_es_visible()
    {
        var contexto = Contexto();
        var respuesta = new RegistroAuditoriaDto(Guid.NewGuid(), "Documento", DocumentoId,
            "Modificado", null, DateTime.UtcNow, "{\"ArchivoUrl\":\"" + ClaveDelFichero + "\"}", null);
        var mediator = new MediatorFalso(respuesta, Documento());
        var resultado = await AuditoriaEndpoints.ServirArchivoAnteriorAsync(DocumentoId, contexto, mediator,
            new AlmacenConElFichero(), new RegistroDeAccesosEspia(), new FabricaDeRegistroEspia(),
            DispatchProxy.Create<IAlcanceDatosService, AlcanceRestringidoProxy>(), CancellationToken.None);
        await resultado.ExecuteAsync(contexto);

        contexto.Response.StatusCode.Should().Be(200);
        mediator.DocumentosConsultados.Should().Equal(DocumentoId);
    }

    [Fact]
    public async Task Auditoria_con_ambito_restringido_y_un_42501_al_consultar_el_Documento_responde_403_antes_de_abrir()
    {
        var causa = new FalloBaseDatos("42501", false);
        var contexto = Contexto();
        contexto.Features.Set<IStatusCodePagesFeature>(new StatusCodePagesFeature());
        var registro = new RegistroDeAccesosEspia();
        var avisos = new FabricaDeRegistroEspia();
        var respuesta = new RegistroAuditoriaDto(Guid.NewGuid(), "Documento", DocumentoId,
            "Modificado", null, DateTime.UtcNow, "{\"ArchivoUrl\":\"" + ClaveDelFichero + "\"}", null);
        var resultado = await AuditoriaEndpoints.ServirArchivoAnteriorAsync(DocumentoId, contexto,
            new MediatorFalso(respuesta, causa), new AlmacenQueNoSeToca(), registro, avisos,
            DispatchProxy.Create<IAlcanceDatosService, AlcanceRestringidoProxy>(), CancellationToken.None);
        await resultado.ExecuteAsync(contexto);

        contexto.Response.StatusCode.Should().Be(403);
        registro.Accesos.Should().BeEmpty();
        avisos.DebeLlevarSoloElDiagnosticoDe(causa);
    }

    [Fact]
    public async Task Auditoria_rechaza_un_nombre_con_puntos_antes_de_llegar_al_almacen()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IMediator>(new MediatorFalso(null));
        builder.Services.AddSingleton<IFileStorageService>(new AlmacenQueNoSeToca());
        builder.Services.AddSingleton<IRegistroAccesoDocumentoSensibleService>(new RegistroDeAccesosEspia());
        builder.Services.AddSingleton(DispatchProxy.Create<IAlcanceDatosService, AlcanceRestringidoProxy>());
        builder.Services.AddSingleton<Microsoft.AspNetCore.Identity.UserManager<CaeManager.Infrastructure.Identity.ApplicationUser>>(
            _ => throw new NotSupportedException("La exportación no se ejecuta en esta prueba."));
        await using var app = builder.Build();
        app.MapAuditoriaEndpoints();
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == "/auditoria/{id:guid}/archivo-anterior");
        endpoint.RoutePattern.Parameters.Single().ParameterPolicies.Single().Content.Should().Be("guid");
        var contexto = new DefaultHttpContext { RequestServices = app.Services };
        contexto.Request.RouteValues["id"] = "../secreto.pdf";
        contexto.Response.Body = new MemoryStream();

        // Ejecuta el binding del endpoint sin host ni red; el router también exige {id:guid}.
        await endpoint.RequestDelegate!(contexto);

        contexto.Response.StatusCode.Should().Be(400);
    }

    public class AlcanceRestringidoProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IAlcanceDatosService.TieneAccesoTotalAsync)
                ? Task.FromResult(false)
                : throw new NotSupportedException();
    }

    // ── Andamiaje ─────────────────────────────────────────────────────────

    private static DocumentoDetalleDto Documento() => new(
        Id: DocumentoId,
        Ambito: AmbitoAplicacion.Trabajador,
        PropietarioNombre: "Ana Ruiz",
        TipoDocumentoNombre: "Formación PRL",
        TipoDocumentoAplicaVencimientoAutomatico: true,
        FechaEmision: new DateOnly(2026, 1, 10),
        FechaVencimiento: new DateOnly(2027, 1, 10),
        EstadoVigencia: EstadoVigenciaDocumento.VenceEnFecha,
        ArchivoUrl: ClaveDelFichero,
        Comentarios: null,
        TipoDocumentoDescripcion: null,
        TipoDocumentoCriteriosValidacion: null,
        TipoDocumentoSeSolicitaA: null,
        TipoDocumentoObservaciones: null,
        Version: Guid.NewGuid(),
        TipoDocumentoPerfilDocumentoOficial: PerfilDocumentoOficial.Ninguno,
        EmpresaId: null,
        NombreArchivoDescarga: "formacion-prl.pdf");

    private sealed class IdentidadDeSalida : IActorAuditoria, ITenantActual, IRegistroAccesoDatoSensibleRepository
    {
        public Guid? TenantId { get; init; } = Guid.NewGuid();
        public Guid Usuario { get; set; } = Guid.NewGuid();
        public Guid? UsuarioTrasLaLectura { get; set; }
        public bool Fallar { get; set; }
        public List<RegistroAuditoria> Filas { get; } = [];
        public Task<ActorAuditoria> ObtenerAsync()
        {
            var actual = ActorAuditoria.Normal(Usuario);
            if (UsuarioTrasLaLectura is { } siguiente)
            {
                Usuario = siguiente;
                UsuarioTrasLaLectura = null;
            }
            return Task.FromResult(actual);
        }
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => ActorAuditoria.Normal(Usuario);
        public Task GuardarAsync(RegistroAuditoria registro, CancellationToken cancellationToken = default)
        {
            if (Fallar) throw new InvalidOperationException("Fallo al registrar la confirmación");
            Filas.Add(registro);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_zip_exige_confirmar_las_copias_revisadas_por_el_mismo_actor(bool empresa)
    {
        var identidad = new IdentidadDeSalida();
        using var servicios = new ServiceCollection().AddLogging().AddLocalization()
            .AddSingleton<IActorAuditoria>(identidad).AddSingleton<ITenantActual>(identidad)
            .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .AddSingleton(new RegistroConfirmacionFirma(identidad, identidad)).BuildServiceProvider();
        var avisos = new FabricaDeRegistroEspia();
        var actor = identidad.Usuario;
        var destino = Guid.NewGuid();
        async Task<DefaultHttpContext> Pedir(string? aceptacion, string huella = "uno", bool enlace = false, Action? alDeshacer = null)
        {
            var revision = new RevisionFirmas([new AvisoFirma(DocumentoId, huella, "Hay varias firmas", "alta.pdf")]);
            var contexto = new DefaultHttpContext { RequestServices = servicios };
            contexto.Response.Body = new MemoryStream();
            if (!enlace) contexto.Request.Headers["X-Descarga-Talveg"] = "1";
            if (aceptacion is not null) contexto.Request.Headers["X-Confirmar-Firmas"] = aceptacion;
            var bytes = Encoding.UTF8.GetBytes("archivo del paquete");
            var mediador = new MediatorFalso(empresa
                ? Result.Exito(new PaqueteEmpresaDescargaDto("empresa.zip", bytes) { Revision = revision })
                : Result.Exito(new PaqueteDocumentalDescargaDto("visita.zip", bytes) { Revision = revision }))
            {
                Revision = revision,
                DeshacerAntesDeReintentar = alDeshacer
            };
            var resultado = empresa
                ? await EmpresasEndpoints.ServirPaqueteAsync(DocumentoId, contexto, mediador, avisos, default, destino.ToString())
                : await VisitasEndpoints.ServirPaqueteAsync(DocumentoId, contexto, mediador, avisos, default);
            await resultado.ExecuteAsync(contexto);
            return contexto;
        }

        var directo = await Pedir(null, enlace: true);
        directo.Response.StatusCode.Should().Be(409);
        LeerCuerpo(directo).Should().Contain("varias firmas").And.Contain("Confirmar y continuar").And.NotContain("archivo del paquete");
        if (empresa) LeerCuerpo(directo).Should().Contain(destino.ToString());
        using (new CulturaTemporal("ca-ES"))
        {
            var enlace = await Pedir(null, enlace: true);
            enlace.Response.StatusCode.Should().Be(409);
            LeerCuerpo(enlace).Should().Contain("Revisar les signatures").And.Contain("Confirma i continua");
        }
        var primero = await Pedir(null);
        primero.Response.StatusCode.Should().Be(409);
        LeerCuerpo(primero).Should().Contain("alta.pdf").And.Contain("varias firmas");
        var reto = primero.Response.Headers["X-Revision-Firmas"].ToString();
        reto.Should().NotBeEmpty();
        (await Pedir(reto, "otra")).Response.StatusCode.Should().Be(409);
        identidad.Usuario = Guid.NewGuid();
        (await Pedir(reto)).Response.StatusCode.Should().Be(409);
        identidad.Filas.Should().BeEmpty();
        identidad.Usuario = actor;
        // El reto coincide al leerlo, pero al escribir ya figura otro Actor real.
        identidad.UsuarioTrasLaLectura = Guid.NewGuid();
        var conCambioDeActor = () => Pedir(reto);
        await conCambioDeActor.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("No se pudo identificar a quien confirma la salida.");
        identidad.Filas.Should().BeEmpty();
        identidad.Usuario = actor;
        identidad.Fallar = true;
        var sinRegistro = () => Pedir(reto);
        await sinRegistro.Should().ThrowAsync<InvalidOperationException>().WithMessage("Fallo al registrar la confirmación");
        identidad.Filas.Should().BeEmpty();
        identidad.Fallar = false;
        using var cambioDeIdioma = new CulturaTemporal("ca-ES");
        var aceptado = await Pedir(reto);
        aceptado.Response.StatusCode.Should().Be(200);
        LeerCuerpo(aceptado).Should().Be("archivo del paquete");
        identidad.Filas.Should().ContainSingle().Which.ActorRealUsuarioId.Should().Be(actor);
        using var datos = System.Text.Json.JsonDocument.Parse(identidad.Filas.Single().DatosDespues!);
        datos.RootElement.GetProperty("via").GetString().Should().Be(empresa ? "ZIP de Empresa" : "ZIP de Visita");

        identidad.Filas.Clear();
        (await Pedir(reto, alDeshacer: identidad.Filas.Clear)).Response.StatusCode.Should().Be(200);
        identidad.Filas.Should().ContainSingle("el intento deshecho no deja una aceptación reutilizable sin auditoría");

        identidad.Filas.Clear();
        var segundoIntento = await Pedir(reto, alDeshacer: () =>
        {
            identidad.Filas.Should().ContainSingle().Which.ActorRealUsuarioId.Should().Be(actor);
            identidad.Filas.Clear();
            identidad.Usuario = Guid.NewGuid();
        });
        segundoIntento.Response.StatusCode.Should().Be(409);
        LeerCuerpo(segundoIntento).Should().NotContain("archivo del paquete");
        identidad.Filas.Should().BeEmpty("el reto del primer Actor real no autoriza el segundo intento");
    }

    public class DocumentosDelPortal : DispatchProxy
    {
        public FirmaEnCampoDocumento Firma { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Documentos" => new TestAsyncQueryable<CaeManager.Domain.Documentos.Documento>(
                Array.Empty<CaeManager.Domain.Documentos.Documento>().AsQueryable()),
            "get_FirmasEnCampoDocumento" => new TestAsyncQueryable<FirmaEnCampoDocumento>(new[] { Firma }.AsQueryable()),
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }

    [Fact]
    public async Task El_visor_del_portal_exige_confirmar_y_solo_entonces_registra_y_entrega_el_PDF()
    {
        var huella = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(AlmacenConElFichero.Contenido)));
        var documentos = DispatchProxy.Create<IDocumentosQueryContext, DocumentosDelPortal>();
        ((DocumentosDelPortal)documentos).Firma = new FirmaEnCampoDocumento(
            DocumentoId, Guid.NewGuid(), "Ana", "Usuario", DateTime.UtcNow, null, huella);
        var plantillas = new PlantillasQueryContextFalso();
        plantillas.ListaDocumentosGenerados.Add(new DocumentoGenerado(
            plantillas.ConFirmaObligatoria(RolFirmantePlantilla.Otro), DocumentoId, "{}", Guid.NewGuid(),
            DateTime.UtcNow, trabajadorId: Guid.NewGuid()));
        var identidad = new IdentidadDeSalida { TenantId = plantillas.ListaDocumentosGenerados.Single().TenantId };
        using var servicios = new ServiceCollection().AddLogging().AddLocalization()
            .AddSingleton<IActorAuditoria>(identidad).AddSingleton<ITenantActual>(identidad)
            .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .AddSingleton(new RegistroConfirmacionFirma(identidad, identidad))
            .AddSingleton(new ConsultaFirmaPortal(plantillas, new CentrosQueryContextFalso(),
                new TrabajadoresQueryContextFalso(), documentos, identidad)).BuildServiceProvider();
        var registro = new RegistroDeAccesosEspia();
        var mediator = new MediatorFalso(Documento() with { LecturaDePortal = true, HuellaFirma = huella });
        async Task<DefaultHttpContext> Abrir(string? respuesta)
        {
            var contexto = new DefaultHttpContext { RequestServices = servicios };
            contexto.Response.Body = new MemoryStream();
            if (respuesta is not null) contexto.Request.QueryString = QueryString.Create("confirmarFirmas", respuesta);
            var resultado = await DocumentosEndpoints.ServirArchivoAsync(DocumentoId, contexto, mediator,
                new AlmacenConElFichero(), registro, new FabricaDeRegistroEspia(), default);
            await resultado.ExecuteAsync(contexto);
            return contexto;
        }

        var aviso = await Abrir(null);
        aviso.Response.StatusCode.Should().Be(409);
        var html = LeerCuerpo(aviso);
        html.Should().Contain("rol").And.NotContain(AlmacenConElFichero.Contenido);
        registro.Accesos.Should().BeEmpty();
        identidad.Filas.Should().BeEmpty();
        var reto = html.Split("name=\"confirmarFirmas\" value=\"")[1].Split('"')[0];
        var confirmado = await Abrir(reto);
        LeerCuerpo(confirmado).Should().Be(AlmacenConElFichero.Contenido);
        registro.Accesos.Should().ContainSingle();
        identidad.Filas.Should().ContainSingle().Which.ActorRealUsuarioId.Should().Be(identidad.Usuario);
    }

    /// <summary><c>RequestServices</c> con registro y un <c>Body</c> escribible: lo que un <c>IResult</c> necesita para ejecutarse de verdad.</summary>
    private static DefaultHttpContext Contexto()
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();

        var contexto = new DefaultHttpContext { RequestServices = servicios.BuildServiceProvider() };
        contexto.Response.Body = new MemoryStream();
        return contexto;
    }

    private static string LeerCuerpo(HttpContext contexto) =>
        Encoding.UTF8.GetString(((MemoryStream)contexto.Response.Body).ToArray());

    /// <summary>Lo que hace <c>DiskFileStorageService.AbrirAsync</c> cuando el fichero no está: la excepción lleva la clave en <c>FileName</c>.</summary>
    private sealed class AlmacenSinElFichero : IFileStorageService
    {
        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new FileNotFoundException("No encontramos el archivo solicitado.", identificador);

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class AlmacenConElFichero : IFileStorageService
    {
        internal const string Contenido = "%PDF-de-prueba";

        public MemoryStream? UltimoFlujo { get; private set; }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            UltimoFlujo = new MemoryStream(Encoding.UTF8.GetBytes(Contenido));
            return Task.FromResult<Stream>(UltimoFlujo);
        }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class AlmacenQueNoSeToca : IFileStorageService
    {
        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Sin adjunto no hay nada que abrir.");

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RegistroDeAccesosEspia : IRegistroAccesoDocumentoSensibleService
    {
        public List<(Guid DocumentoId, TipoAccesoDocumentoSensible Tipo)> Accesos { get; } = [];

        public Task RegistrarSiSensibleAsync(Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default)
        {
            Accesos.Add((documentoId, tipoAcceso));
            return Task.CompletedTask;
        }

        public Task RegistrarSiSensibleAsync(
            Guid recursoId, Guid tipoDocumentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            RegistrarSiSensibleAsync(recursoId, tipoAcceso, cancellationToken);
    }

    private sealed class RegistroQueLanzaFicheroNoEncontrado : IRegistroAccesoDocumentoSensibleService
    {
        public Task RegistrarSiSensibleAsync(Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            throw new FileNotFoundException("no es el archivo del almacén");

        public Task RegistrarSiSensibleAsync(
            Guid recursoId, Guid tipoDocumentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            RegistrarSiSensibleAsync(recursoId, tipoAcceso, cancellationToken);
    }

    /// <summary>Lo que hace el servicio real cuando la base rechaza el registro.</summary>
    private sealed class RegistroQueNoRegistra(int fallo) : IRegistroAccesoDocumentoSensibleService
    {
        public Task RegistrarSiSensibleAsync(Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            throw fallo switch
            {
                0 => new AccesoDocumentoSensibleNoRegistradoException(documentoId),
                1 => new TimeoutException(),
                2 => new FalloBaseDatos("42501", false),
                3 => new DbUpdateException("rechazo", new FalloBaseDatos("42501", false)),
                4 => new FalloBaseDatos("08006", true),
                5 => new DbUpdateException("transitorio", new FalloBaseDatos("08006", true)),
                6 => new InvalidOperationException("transitorio", new FalloBaseDatos("08006", true)),
                7 => new InvalidOperationException("transitorio", new DbUpdateException("escritura", new FalloBaseDatos("08006", true))),
                8 => new InvalidOperationException("transitorio", new TimeoutException()),
                9 => new RetryLimitExceededException("reintentos agotados", new DbUpdateException("escritura", new FalloBaseDatos("08006", true))),
                11 => new OperationCanceledException(),
                _ => new InvalidOperationException()
            };

        public Task RegistrarSiSensibleAsync(
            Guid recursoId, Guid tipoDocumentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            RegistrarSiSensibleAsync(recursoId, tipoAcceso, cancellationToken);
    }

    private sealed class FalloBaseDatos(string sqlState, bool transitorio) : DbException
    {
        public override string SqlState => sqlState;
        public override bool IsTransient => transitorio;
    }

    private sealed class FabricaDeRegistroEspia : ILoggerFactory, ILogger
    {
        public List<(LogLevel Nivel, string Mensaje)> Entradas { get; } = [];

        public List<Exception?> Excepciones { get; } = [];

        /// <summary>El registro nombra el tipo y el SqlState de cada causa, sin recibir la excepción ni copiar sus mensajes.</summary>
        public void DebeLlevarSoloElDiagnosticoDe(Exception excepcion)
        {
            Excepciones.Should().ContainSingle().Which.Should().BeNull();
            var mensaje = Entradas.Should().ContainSingle().Subject.Mensaje;
            foreach (var causa in DiagnosticoExcepcion.EnumerarCausas(excepcion))
            {
                mensaje.Should().Contain(causa.GetType().Name).And.NotContain(causa.Message);
                if (causa is DbException { SqlState: { } estado }) mensaje.Should().Contain($"SqlState: {estado}");
            }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Excepciones.Add(exception);
            Entradas.Add((logLevel, formatter(state, exception) + (exception is null ? string.Empty : " " + exception)));
        }
    }

    public class AlcanceTotalProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IAlcanceDatosService.TieneAccesoTotalAsync)
                ? Task.FromResult(true)
                : throw new NotSupportedException();
    }

    private sealed class MediatorFalso(object? respuesta, object? documentoVisible = null) : IMediator
    {
        public List<Guid> DocumentosConsultados { get; } = [];
        public RevisionFirmas? Revision { get; init; }
        public Action? DeshacerAntesDeReintentar { get; init; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (Revision is { } revision)
                return EntregarAsync<TResponse>(request, revision);
            if (request is ObtenerDocumentoPorIdQuery consulta && respuesta is RegistroAuditoriaDto)
            {
                DocumentosConsultados.Add(consulta.Id);
                return documentoVisible is Exception fallo ? Task.FromException<TResponse>(fallo) : Task.FromResult((TResponse)documentoVisible!);
            }
            return respuesta is Exception ex ? Task.FromException<TResponse>(ex) : Task.FromResult((TResponse)respuesta!);
        }

        private async Task<TResponse> EntregarAsync<TResponse>(object request, RevisionFirmas revision)
        {
            var confirmar = request switch
            {
                DescargarPaqueteEmpresaQuery empresa => empresa.ConfirmarFirmasAsync!,
                ObtenerPaqueteDocumentalVisitaQuery visita => visita.ConfirmarFirmasAsync!,
                _ => throw new NotSupportedException()
            };
            if (await confirmar(revision) && DeshacerAntesDeReintentar is { } deshacer)
            {
                deshacer();
                await confirmar(revision);
            }
            return (TResponse)respuesta!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default)
            where TRequest : IRequest => Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult(respuesta);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
