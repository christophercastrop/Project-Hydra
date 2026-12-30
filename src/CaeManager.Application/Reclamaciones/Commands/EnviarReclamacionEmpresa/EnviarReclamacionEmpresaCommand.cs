using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresa;

/// <summary>
/// Envía el lote de reclamación de DOCUMENTOS DE EMPRESA a la Empresa
/// contraparte que es su titular (DEC-7, "todos los documentos de empresa de
/// una empresa") — hermano de <c>EnviarReclamacionCommand</c>, que cubre los
/// documentos de Trabajador y cuyo titular es la Empresa contraparte en
/// posición de cliente.
///
/// Comando propio y no un parámetro más del otro: lo que cambia entre los dos
/// no es un dato sino el camino entero —qué documentos son reclamables
/// (aquí <c>Documento.EmpresaId</c> directo, allí
/// Trabajador→Asignación→Centro), de qué agenda salen los destinatarios, y
/// qué columnas tiene el correo—. Meterlos en un mismo comando obligaría a un
/// ámbito con valor por defecto, y un llamador que se lo olvidara reclamaría
/// al titular equivocado en silencio. La cola común —buzón, envío, registro
/// append-only y evento— sí se comparte, en
/// <see cref="IRegistroEnvioReclamacionService"/>.
///
/// MVP1 es siempre manual (el Gestor CAE revisa la vista previa y pulsa
/// Enviar). DocumentoIds llega de esa vista previa, así que se recarga y
/// revalida server-side con el MISMO criterio de "reclamable" que
/// <see cref="Queries.ObtenerLoteReclamacionEmpresa.ObtenerLoteReclamacionEmpresaQuery"/>
/// (incluida la ventana de 3 meses): un Id que ya no cumple esos criterios
/// hace fallar el envío ENTERO en vez de mandar una parte sin avisar
/// (revisión 2026-09-11) — ver el razonamiento completo en el docstring
/// gemelo de <c>EnviarReclamacionCommand</c>.
/// </summary>
/// <param name="ContactoIdsSeleccionados">
/// Contactos marcados a mano en la pantalla. Null/vacío = "los que resuelva la
/// agenda de la Empresa", que es el camino normal; con valor, manda lo que
/// eligió el gestor — revalidado igualmente contra la agenda real, no se
/// confía en la UI.
/// </param>
/// <param name="Pendientes">
/// Lo que se pide sin vencimiento en el MISMO correo: documentos de Empresa que faltan y «Sin confirmar» sin fecha. Misma
/// regla y mismo todo o nada que en <see cref="EnviarReclamacionCommand"/> (ver su docstring): no es otro flujo.
/// </param>
/// <param name="CorreosAdicionales">Destinatarios añadidos a mano además de la agenda; ver <see cref="EnviarReclamacionCommand"/>.</param>
/// <param name="CorreosEnCopia">Direcciones en copia (CC) del mismo envío; ver <see cref="EnviarReclamacionCommand"/>.</param>
[AreaDelEncargo("Reclamaciones")]
public record EnviarReclamacionEmpresaCommand(
    Guid EmpresaId,
    IReadOnlyList<Guid> DocumentoIds,
    IReadOnlyList<Guid>? ContactoIdsSeleccionados = null,
    IReadOnlyList<PendienteSinFecha>? Pendientes = null,
    IReadOnlyList<string>? CorreosAdicionales = null,
    IReadOnlyList<string>? CorreosEnCopia = null) : ICommand<EnvioReclamacionResultado>
{
    public IReadOnlyList<Guid>? CentrosParaPlazos { get; init; }
    /// <summary>Direcciones de la agenda mostradas al confirmar. Los correos manuales viajan aparte.</summary>
    public IReadOnlyList<string>? CorreosConfirmados { get; init; }
    public IdiomaPreferido? IdiomaConfirmado { get; init; }
    public IReadOnlyList<PlazoReclamado>? PlazosConfirmados { get; init; }
}

public class EnviarReclamacionEmpresaCommandHandler(
    IEmpresasQueryContext empresasContext,
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IAlcanceDatosService alcanceDatos,
    Contactos.IResolucionDestinatariosAgendaService resolucionDestinatarios,
    IRegistroEnvioReclamacionService registroEnvio,
    IPendientesDeReclamacionService pendientesDeReclamacion)
    : IRequestHandler<EnviarReclamacionEmpresaCommand, Result<EnvioReclamacionResultado>>
{
    public async Task<Result<EnvioReclamacionResultado>> Handle(EnviarReclamacionEmpresaCommand request, CancellationToken cancellationToken)
    {
        var preparada = await PrepararAsync(request, cancellationToken);
        if (preparada.EsFallido)
            return Result.Fallo<EnvioReclamacionResultado>(preparada.Error);

        var p = preparada.Valor;
        var envio = await registroEnvio.EnviarYRegistrarAsync(
            new TitularReclamacion(p.TitularId, p.TitularRazonSocial, AmbitoAplicacion.Empresa),
            p.DocumentoIds, p.CorreosParaEnviar, p.Asunto, p.CuerpoHtml, cancellationToken, p.DocumentosQueFaltan, p.EnCopia, p.Plazos, p.Idioma);

        if (envio is EntregaParcialReclamacion parcial)
            return parcial;

        return envio.EsFallido
            ? Result.Fallo<EnvioReclamacionResultado>(envio.Error)
            : Result.Exito(new EnvioReclamacionResultado(p.DocumentoIds, p.CorreosParaEnviar, p.DocumentosQueFaltan.Count, p.EnCopia));
    }

    /// <summary>Misma idea que <c>EnviarReclamacionCommandHandler.PrepararAsync</c>: decide qué se envía y a quién, sin enviar; el envío y la vista previa comparten esta única implementación.</summary>
    public async Task<Result<ReclamacionPreparada>> PrepararAsync(EnviarReclamacionEmpresaCommand request, CancellationToken cancellationToken)
    {
        // Cartera de Empresas, no de Clientes: reclamar es escribir historial y
        // mandar un correo en nombre del tenant, así que la puerta va antes de
        // leer nada (CLAUDE.md § 14 — una coordenada de contexto no es
        // autoridad).
        if (!await alcanceDatos.EmpresaParaGestionVisibleAsync(request.EmpresaId, cancellationToken))
            return Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.SinAcceso", "No tienes acceso a esta empresa."));

        var empresa = await empresasContext.Empresas
            .FirstOrDefaultAsync(e => e.Id == request.EmpresaId, cancellationToken);
        if (empresa is null)
            return Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.EmpresaNoEncontrada", "No encontramos esta empresa."));

        var pedidos = request.Pendientes ?? [];
        if (request.DocumentoIds.Count == 0 && pedidos.Count == 0)
            return Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.SinDocumentos", "Selecciona al menos un documento a reclamar."));

        var idsSolicitados = request.DocumentoIds.Distinct().ToList();

        // Misma ventana que ObtenerLoteReclamacionEmpresaQuery (3 meses, sin
        // límite inferior), además de los criterios de siempre revalidados
        // contra la base: que el documento siga siendo de ESTA Empresa y de
        // ámbito Empresa. Sin el filtro de ámbito, un Id de un documento de
        // Cliente de la misma Empresa contraparte entraría en el lote.
        var hoy = DiaDeNegocio.Hoy();

        var idsParaPlazos = idsSolicitados.Concat(pedidos.Select(p => p.DocumentoId).OfType<Guid>()).Distinct().ToList();
        var documentos = documentosContext.Documentos.Operativos()
            .Where(d => idsParaPlazos.Contains(d.Id) && d.EmpresaId == request.EmpresaId);
        var adelantos = await pendientesDeReclamacion.LeerAdelantosAsync(
            null, documentos, hoy, request.CentrosParaPlazos, cancellationToken);
        if (pedidos.Any(p => p.DocumentoId is { } id && adelantos.ContainsKey(id)))
            return Result.Fallo<ReclamacionPreparada>(PendientesDeReclamacionService.ErrorDesactualizados());

        var filas = await (
            from documento in documentos.Reclamables(hoy, adelantos)
            where idsSolicitados.Contains(documento.Id)
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            where tipoDocumento.AmbitoAplicacion == AmbitoAplicacion.Empresa
            select new
            {
                DocumentoId = documento.Id,
                TipoDocumentoId = tipoDocumento.Id,
                TipoDocumentoNombre = tipoDocumento.Nombre,
                documento.FechaVencimiento,
                documento.EstadoVigencia,
                documento.FechaEmision,
                documento.EsRenuncia
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        if (filas.Any(f => adelantos.SeCorrigioTrasLeerElPlazo(f.DocumentoId, f.EstadoVigencia, f.FechaVencimiento, f.FechaEmision, f.EsRenuncia)))
            return Result.Fallo<ReclamacionPreparada>(ReclamacionPreparada.ErrorPlazosDesactualizados());

        if (idsSolicitados.Count > 0 && filas.Count == 0)
        {
            return Result.Fallo<ReclamacionPreparada>(Error.Crear(
                "Reclamacion.SinDocumentosValidos",
                "Ninguno de los documentos seleccionados sigue siendo reclamable para esta empresa — puede que ya se hayan renovado."));
        }

        // Todo o nada (revisión 2026-09-11), igual que EnviarReclamacionCommand:
        // si algo de lo pedido ya no es reclamable, el envío entero falla en
        // vez de mandar solo lo que sobrevivió.
        var idsEncontrados = filas.Select(f => f.DocumentoId).ToHashSet();
        if (idsSolicitados.Exists(id => !idsEncontrados.Contains(id)))
        {
            return Result.Fallo<ReclamacionPreparada>(Error.Crear(
                "Reclamacion.DocumentosDesactualizados",
                "Algunos de los documentos seleccionados ya no son reclamables — puede que se hayan renovado o hayan salido de la ventana de reclamación. Actualiza la vista antes de volver a intentarlo."));
        }

        // Lo que se pide sin vencimiento: se revalida contra la base con la misma regla que lo ofreció el lote (todo o nada).
        var pendientes = await pendientesDeReclamacion.ResolverParaEmpresaAsync(request.EmpresaId, pedidos, cancellationToken);
        if (pendientes.EsFallido)
            return Result.Fallo<ReclamacionPreparada>(pendientes.Error);

        var resueltos = await resolucionDestinatarios.ResolverParaEmpresaAsync(
            request.EmpresaId,
            filas.Select(f => f.TipoDocumentoId).Concat(pendientes.Valor.Select(p => p.TipoDocumentoId)).Distinct().ToList(),
            cancellationToken);

        // La selección manual se filtra CONTRA lo resuelto, no lo sustituye:
        // así un Id de contacto de otra Empresa colado a mano no se convierte
        // en destinatario. Mismo "todo o nada" que con los documentos.
        if (request.ContactoIdsSeleccionados is { Count: > 0 } seleccionados)
        {
            var contactoIdsResueltos = resueltos.Select(d => d.ContactoId).ToHashSet();
            if (seleccionados.Any(id => !contactoIdsResueltos.Contains(id)))
            {
                return Result.Fallo<ReclamacionPreparada>(Error.Crear(
                    "Reclamacion.ContactosDesactualizados",
                    "Alguno de los contactos seleccionados ya no está en la agenda para esta documentación. Actualiza la vista antes de volver a intentarlo."));
            }

            resueltos = [.. resueltos.Where(d => seleccionados.Contains(d.ContactoId))];
        }

        if (resueltos.Count == 0)
        {
            return Result.Fallo<ReclamacionPreparada>(Error.Crear(
                "Reclamacion.SinDestinatario",
                "No hay ningún contacto en la agenda al que reclamar esta documentación — añade uno en la ficha de la empresa."));
        }

        var documentoIds = filas.Select(f => f.DocumentoId)
            .Concat(pendientes.Valor.Where(p => p.DocumentoId is not null).Select(p => p.DocumentoId!.Value))
            .Distinct().ToList();
        var destinatarios = resueltos.Select(d => d.Email).Distinct().ToList();
        if (request.CorreosConfirmados is { } confirmados && !confirmados.ToHashSet(StringComparer.Ordinal).SetEquals(destinatarios))
            return Result.Fallo<ReclamacionPreparada>(EnviarReclamacionCommand.ErrorCorreosDesactualizados);

        var extra = DestinatariosExtraDeReclamacion.Resolver(request.CorreosAdicionales, request.CorreosEnCopia, destinatarios);
        if (extra.EsFallido)
            return Result.Fallo<ReclamacionPreparada>(extra.Error);

        var idioma = IdiomaReclamacion.DelGrupo(resueltos);
        if (request.IdiomaConfirmado is { } confirmado && confirmado != idioma)
            return Result.Fallo<ReclamacionPreparada>(ReclamacionPreparada.ErrorIdiomaDesactualizado());
        var asunto = EnviarReclamacionCommandHandler.ConstruirAsunto(empresa.RazonSocial, idioma);
        var lineas = filas.Select(f =>
        {
            var centro = adelantos.ParaEmpresa(f.DocumentoId);
            var plazo = new PlazoReclamado(f.DocumentoId, centro?.Fecha ?? f.FechaVencimiento!.Value, centro?.CentroId);
            return (Tipo: VentanaReclamacion.RotuloDocumento(f.TipoDocumentoNombre, centro), Plazo: plazo);
        }).ToList();
        var cuerpoHtml = ConstruirCuerpoHtml(
            empresa.RazonSocial, lineas.Select(l => (l.Tipo, l.Plazo.Fecha)), pendientes.Valor, idioma);

        return new ReclamacionPreparada(
            request.EmpresaId, empresa.RazonSocial, documentoIds, destinatarios,
            [.. resueltos.GroupBy(d => d.Email).Select(g => g.First())], asunto, cuerpoHtml, pendientes.Valor, extra.Valor)
        {
            ContactosDeAgenda = [.. resueltos],
            Idioma = idioma,
            Plazos = [.. lineas.Select(l => l.Plazo)]
        }.ValidarPlazos(request.PlazosConfirmados);
    }

    /// <summary>
    /// Mismo correo que el de Trabajador menos la columna "Trabajador": en un
    /// documento de empresa el propietario es la propia destinataria, así que
    /// repetir su razón social en cada fila no informaría de nada.
    /// </summary>
    public static string ConstruirCuerpoHtml(
        string razonSocialEmpresa,
        IEnumerable<(string TipoDocumentoNombre, DateOnly FechaVencimiento)> documentos,
        IReadOnlyList<DocumentoPendienteDto>? pendientes = null,
        IdiomaPreferido idioma = IdiomaPreferido.Espanol)
    {
        string Texto(string clave) => IdiomaReclamacion.Texto(idioma, clave);
        var builder = new StringBuilder();
        builder.Append("<p>").Append(Texto("Saludo")).Append(" ").Append(System.Net.WebUtility.HtmlEncode(razonSocialEmpresa)).Append(",</p>");

        var lista = documentos.ToList();
        // Con pendientes y sin nada que venza, la sección de vencimientos sobra; sin pendientes sale como siempre (aunque esté vacía).
        if (lista.Count > 0 || pendientes is not { Count: > 0 })
        {
            builder.Append("<p>").Append(Texto("Vencen")).Append("</p>");
            builder.Append("<table style=\"border-collapse:collapse;width:100%\"><caption>").Append(IdiomaReclamacion.Cantidad(idioma, lista.Count)).Append("</caption><thead><tr>")
                .Append("<th style=\"text-align:left;border-bottom:1px solid #ccc;padding:4px\">").Append(Texto("Documento")).Append("</th>")
                .Append("<th style=\"text-align:left;border-bottom:1px solid #ccc;padding:4px\">").Append(Texto("Vencimiento")).Append("</th>")
                .Append("</tr></thead><tbody>");

            foreach (var (tipoDocumentoNombre, fechaVencimiento) in lista.OrderBy(d => d.FechaVencimiento)
                     .ThenBy(d => d.TipoDocumentoNombre, StringComparer.Ordinal))
            {
                builder.Append("<tr>")
                    .Append("<td style=\"padding:4px\">").Append(System.Net.WebUtility.HtmlEncode(tipoDocumentoNombre)).Append("</td>")
                    .Append("<td style=\"padding:4px\">").Append(fechaVencimiento.ToString("dd/MM/yyyy", IdiomaReclamacion.Cultura(idioma))).Append("</td>")
                    .Append("</tr>");
            }

            builder.Append("</tbody></table>");
        }

        CorreoReclamacionPendientes.Anexar(builder, pendientes ?? [], conTrabajador: false, idioma);
        builder.Append("<p>").Append(Texto("Gracias")).Append("</p>");
        return builder.ToString();
    }
}
