using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Web.Services;
using System.Text.Json;
using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Domain.Auditoria;
using CaeManager.Web.Exportacion;
using ClosedXML.Excel;
using CaeManager.Infrastructure.Identity;
using MediatR;

namespace CaeManager.Web.Features.Auditoria;

/// <summary>
/// Sirve el archivo que tenía un Documento justo antes de una renovación —
/// AuditoriaInterceptor ya guarda su ArchivoUrl en el JSON de "DatosAntes"
/// de cada Modificado, así que no hace falta ningún cambio de modelo, solo
/// leerlo. Solo Administrador, igual que la propia página de Auditoría.
/// </summary>
public static class AuditoriaEndpoints
{
    public static async Task<IResult> ServirArchivoAnteriorAsync(Guid id, HttpContext contexto, IMediator mediator, IFileStorageService almacenamiento,
            IRegistroAccesoDocumentoSensibleService registroAcceso, ILoggerFactory fabricaRegistro, [Microsoft.AspNetCore.Mvc.FromServices] IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken)
    {
        CabecerasArchivoSensible.ProhibirCache(contexto);

        var registro = await mediator.Send(new ObtenerRegistroAuditoriaPorIdQuery(id), cancellationToken);
        if (registro is null || registro.EntidadTipo != "Documento" || registro.DatosAntes is null)
            return Results.NotFound();

        // Administrador puede tener el ámbito efectivo reducido por la lente de demo.
        // Reutiliza la misma lectura autorizada que el PDF vigente antes de abrir el histórico.
        // El acceso total conserva también la lectura de históricos de Documentos eliminados.
        // Mismo tratamiento del contexto no autorizado que DocumentosEndpoints.ServirArchivoAsync.
        if (!await alcanceDatos.TieneAccesoTotalAsync(cancellationToken))
        {
            try
            {
                if (await mediator.Send(new ObtenerDocumentoPorIdQuery(registro.EntidadId), cancellationToken) is null)
                    return Results.NotFound();
            }
            catch (Exception ex) when (ErroresLecturaSensible.EsContextoNoAutorizado(ex))
            {
                return ErroresLecturaSensible.Responder(contexto, ex, registro.EntidadId,
                    fabricaRegistro.CreateLogger(typeof(AuditoriaEndpoints).FullName!));
            }
        }

        string? archivoUrl = null;
        try
        {
            using var datosAntes = JsonDocument.Parse(registro.DatosAntes);
            if (datosAntes.RootElement.TryGetProperty("ArchivoUrl", out var valor) && valor.ValueKind == JsonValueKind.String)
                archivoUrl = valor.GetString();
        }
        catch (JsonException)
        {
            // DatosAntes mal formado no debería ocurrir (lo escribe el propio
            // interceptor), pero un 404 es más seguro que propagar la excepción.
        }

        if (string.IsNullOrWhiteSpace(archivoUrl))
            return Results.NotFound();

        // DEC-36 (REC-099): se abre primero y se registra después de
        // confirmar que el archivo existe (mismo criterio que
        // DocumentosEndpoints) — registro.EntidadId es el DocumentoId
        // (el tipo ya se comprobó arriba): sigue siendo el mismo
        // Documento aunque el archivo servido sea una versión
        // anterior. Solo la apertura se traduce a 404: una
        // FileNotFoundException del registro de lectura no es un archivo ausente.
        Stream flujo;
        try
        {
            flujo = await almacenamiento.AbrirAsync(archivoUrl, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return ErroresLecturaSensible.ArchivoAusente(registro.EntidadId,
                fabricaRegistro.CreateLogger(typeof(AuditoriaEndpoints).FullName!));
        }
        // Falla en cerrado: sin registro no sale el contenido, y el flujo se cierra.
        try
        {
            await registroAcceso.RegistrarSiSensibleAsync(registro.EntidadId, TipoAccesoDocumentoSensible.VersionAnterior, cancellationToken);
        }
        catch (Exception ex) when (ErroresLecturaSensible.EsMapeable(ex))
        {
            await flujo.DisposeAsync();
            return ErroresLecturaSensible.Responder(contexto, ex, registro.EntidadId,
                fabricaRegistro.CreateLogger(typeof(AuditoriaEndpoints).FullName!));
        }
        catch
        {
            await flujo.DisposeAsync();
            throw;
        }
        return Results.File(flujo, "application/pdf", "documento-anterior.pdf", enableRangeProcessing: true);
    }

    /// <summary>
    /// El filtro es texto libre y el rastro no admite datos personales: solo se nombra un tipo
    /// de entidad del dominio. Cualquier otro valor consta como «otro», porque sí filtró.
    /// </summary>
    private static string? EntidadParaElRastro(string? entidad) =>
        string.IsNullOrWhiteSpace(entidad) ? null : EntidadesDelDominio.Contains(entidad) ? entidad : "otro";

    // La comprobación de credencial guarda un tipo de entidad que no es una clase del Domain: el filtro de la pantalla lo ofrece.
    private static readonly HashSet<string> EntidadesDelDominio =
        typeof(RegistroAuditoria).Assembly.GetExportedTypes().Select(t => t.Name)
            .Append(RegistroAuditoria.EntidadTipoComprobacionCredencial).ToHashSet(StringComparer.Ordinal);

    public static async Task<IResult> ExportarAsync(
        string? entidad, string? desde, string? hasta, IMediator mediator, [Microsoft.AspNetCore.Mvc.FromServices] IRegistroExportacionService registroExportacion,
        [Microsoft.AspNetCore.Mvc.FromServices] Microsoft.Extensions.Localization.IStringLocalizer<Recursos.TextosAuditoria> textos, CancellationToken cancellationToken)
    {
        // Sin «desde»/«hasta» exporta todo el historial (contrato de siempre); la pantalla de
        // Auditoría los envía siempre con el rango que muestra, para que el Excel sea lo que se ve.
        var fechaDesde = RangoFechasAuditoria.Interpretar(desde);
        var fechaHasta = RangoFechasAuditoria.Interpretar(hasta);

        using var libro = new XLWorkbook();
        // Cabeceras y rótulos en el idioma de quien exporta (TextosAuditoria, es-ES y ca-ES), los mismos que la pantalla.
        var hoja = libro.Worksheets.Add(textos["ExcelHoja"].Value);

        // La hoja sale de la aplicación y una celda de Excel no lleva zona: se
        // rotula para que nadie la lea como UTC ni como la hora de su equipo.
        hoja.Cell(1, 1).Value = textos["ExcelColumnaFecha"].Value;
        hoja.Cell(1, 2).Value = textos["ExcelColumnaEntidad"].Value;
        hoja.Cell(1, 3).Value = textos["ExcelColumnaAccion"].Value;
        // Con una impersonación esta columna es el Usuario simulado, y la cabecera lo dice; quien estaba detrás del teclado
        // va aparte. Sin impersonación la celda del Actor real queda vacía: el Actor real es el de esta columna.
        hoja.Cell(1, 4).Value = textos["ExcelColumnaUsuario"].Value;
        hoja.Cell(1, 5).Value = textos["ActorReal"].Value;
        // La columna Entidad lleva el rótulo, y un tipo sin rótulo sale como «Otro tipo de registro». La copia de auditoría no
        // puede perder qué cambió: el tipo tal como está guardado y el identificador del registro van en sus propias columnas.
        hoja.Cell(1, 6).Value = textos["ExcelColumnaTipoRegistrado"].Value;
        hoja.Cell(1, 7).Value = textos["ExcelColumnaIdentificadorRegistro"].Value;
        hoja.Row(1).Style.Font.Bold = true;

        // Pagina en lotes en vez de TamanoPagina: int.MaxValue (P2.7): no
        // materializa todo el histórico de auditoría del tenant de golpe.
        // La caché de nombres de usuario se sigue rellenando una sola vez
        // por UsuarioId (igual que antes con el .Distinct() previo), solo
        // que ahora perezosamente a medida que aparecen en cada lote.
        var usuariosPorId = new Dictionary<Guid, string>();
        var fila = 2;
        await foreach (var registro in PaginadorExportacion.PaginarAsync((pagina, tamanoPagina) =>
            mediator.Send(
                new ObtenerAuditoriaQuery(
                    EntidadTipo: string.IsNullOrWhiteSpace(entidad) ? null : entidad,
                    UsuarioId: null, Pagina: pagina, TamanoPagina: tamanoPagina,
                    DesdeUtc: RangoFechasAuditoria.DesdeUtc(fechaDesde),
                    HastaUtc: RangoFechasAuditoria.HastaUtcExclusivo(fechaHasta)),
                cancellationToken)))
        {
            string nombreUsuario;
            if (registro.UsuarioId is null)
            {
                nombreUsuario = registro.PorClienteEmpresarial ? textos["AutorClienteEmpresarial"].Value : "Sistema";
            }
            else if (!usuariosPorId.TryGetValue(registro.UsuarioId.Value, out nombreUsuario!))
            {
                nombreUsuario = await NombreDeCuentaAsync(mediator, registro.UsuarioId.Value, cancellationToken);
                usuariosPorId[registro.UsuarioId.Value] = nombreUsuario;
            }

            var actorReal = string.Empty;
            if (registro.HayUsuarioSimulado)
            {
                var idActorReal = registro.ActorRealUsuarioId!.Value;
                if (!usuariosPorId.TryGetValue(idActorReal, out var nombreActorReal))
                {
                    nombreActorReal = await NombreDeCuentaAsync(mediator, idActorReal, cancellationToken);
                    usuariosPorId[idActorReal] = nombreActorReal;
                }

                // Una cuenta que Identity no devuelve no se declara «eliminada»: desde aquí no se distingue de otra organización.
                // Una lectura privilegiada sin registrar devuelve cadena vacía: con impersonación eso tampoco puede leerse
                // como «sin impersonación», así que se rotula igual.
                actorReal = nombreActorReal is CuentaNoEncontrada or "" ? textos["ActorRealNombreNoDisponible"].Value : nombreActorReal;
            }

            hoja.Cell(fila, 1).Value = registro.FechaUtc.EnHoraPeninsular();
            // Mismo criterio que la pantalla: sin rótulo, un texto genérico; el valor técnico va en las columnas 6 y 7.
            hoja.Cell(fila, 2).Value = RotulosAuditoria.Entidad(textos, registro.EntidadTipo);
            hoja.Cell(fila, 3).Value = RotulosAuditoria.Accion(textos, registro.Accion);
            // Un nombre que no se sirve (lectura privilegiada sin registrar) se rotula como en la pantalla y en el Actor real.
            hoja.Cell(fila, 4).Value = nombreUsuario is "" ? textos["ActorRealNombreNoDisponible"].Value : nombreUsuario;
            hoja.Cell(fila, 5).Value = actorReal;
            hoja.Cell(fila, 6).Value = registro.EntidadTipo;
            hoja.Cell(fila, 7).Value = registro.EntidadId.ToString();
            fila++;
        }

        hoja.Columns().AdjustToContents();

        // Se escribe directo en el stream que consume la respuesta HTTP
        // (Results.File lo cierra) en vez de bufferear en un MemoryStream
        // y duplicarlo otra vez con ToArray().
        var stream = new MemoryStream();
        libro.SaveAs(stream);
        stream.Position = 0;

        try
        {
            await registroExportacion.RegistrarAsync(
                nameof(RegistroAuditoria), fila - 2,
                CriteriosExportacion.Desde(("listado", "auditoria"), ("entidad", EntidadParaElRastro(entidad)),
                    ("desde", fechaDesde?.ToString(RangoFechasAuditoria.FormatoFecha)),
                    ("hasta", fechaHasta?.ToString(RangoFechasAuditoria.FormatoFecha))),
                cancellationToken);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }

        return Results.File(
            stream,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "auditoria.xlsx");
    }

    private const string CuentaNoEncontrada = "(usuario eliminado)";

    /// <summary>
    /// Nombre para la columna «Usuario» de la exportación. Bajo una Sesión Privilegiada cuya
    /// lectura no quedó registrada (issue #2001) el nombre no se sirve: devuelve cadena vacía en vez
    /// de tumbar la exportación con un 500, y la exportación la rotula «Nombre no disponible», como la
    /// pantalla. Pública para poder probarla (sin InternalsVisibleTo).
    /// </summary>
    public static async Task<string> NombreDeCuentaAsync(IMediator mediator, Guid usuarioId, CancellationToken cancellationToken)
    {
        try
        {
            var usuario = await mediator.Send(new ObtenerNombreCuentaQuery(usuarioId), cancellationToken);
            return usuario?.NombreCompleto ?? usuario?.Email ?? CuentaNoEncontrada;
        }
        catch (LecturaPrivilegiadaNoRegistradaException)
        {
            return string.Empty;
        }
    }

    public static IEndpointRouteBuilder MapAuditoriaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // H2 (Project-Hydra-Negocio/tecnico/docs/ux-audit/14-administracion.md): "con los filtros aplicados"
        // — los filtros de la pantalla son el tipo de entidad y el rango de fechas (el enlace los lleva). Resuelve
        // nombre de usuario con el mismo criterio que Auditoria.razor.cs.
        endpoints.MapGet("/auditoria/exportar.xlsx", ExportarAsync).RequireAuthorization(policy => policy.RequireRole(Roles.Administrador))
        .ExcluidoDelEncargoDeAdministracion();

        endpoints.MapGet("/auditoria/{id:guid}/archivo-anterior", ServirArchivoAnteriorAsync).RequireAuthorization(policy => policy.RequireRole(Roles.Administrador))
        .ExcluidoDelEncargoDeAdministracion();

        return endpoints;
    }
}
