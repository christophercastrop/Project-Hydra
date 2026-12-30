using System.Text;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;

/// <summary>
/// Envía el lote de reclamación de documentos de TRABAJADOR a la Empresa
/// contraparte en posición de cliente — su hermano
/// <c>EnviarReclamacionEmpresaCommand</c> cubre los documentos de empresa,
/// cuyo titular es la propia Empresa a la que pertenecen (DEC-7). Se
/// mantienen separados porque lo que de verdad difiere es el join que decide
/// qué documentos son reclamables (aquí Trabajador→Asignación→Centro, allí
/// Documento.EmpresaId directo) y la agenda que resuelve los destinatarios;
/// la cola común —buzón, envío, registro y evento— la comparten en
/// <see cref="IRegistroEnvioReclamacionService"/>, que es la parte que no
/// puede divergir. MVP1 es siempre manual
/// (el Gestor CAE revisa la vista previa y pulsa Enviar), no hay job en
/// segundo plano todavía. DocumentoIds llega de la vista previa, así que se
/// recarga y revalida server-side (no basta con que la UI solo ofrezca Ids
/// válidos, ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md) con el MISMO
/// criterio de "reclamable" que ObtenerLoteReclamacionQuery (incluida la
/// ventana de 3 meses y el alcance de Trabajadores y Centros visibles del
/// usuario: un Id fuera de su alcance falla como "no reclamable", igual que uno
/// inexistente) — un Id que ya no cumple esos criterios (p. ej. el
/// documento se renovó, o un contacto salió de la agenda, entre que se abrió
/// la vista previa y se pulsó Enviar) hace fallar el envío ENTERO en vez de
/// mandar una parte sin avisar (revisión 2026-09-11): es correo real a
/// terceros. La discrepancia típica en este flujo manual es una carrera
/// corta; un Id ajeno al alcance, en cambio, se rechaza sin más, por eso se
/// revalida contra el alcance real y no contra lo que la UI ofreció.
/// </summary>
/// <param name="CentroId">
/// Centro 360 acota la reclamación a ese Centro —el Trabajador tiene que seguir asignado a él y los plazos son los suyos— y
/// consulta su agenda antes de la del Cliente empresarial.
/// Sin Centro concreto la agenda es la del Cliente empresarial.
/// </param>
/// <param name="ContactoIdsSeleccionados">
/// Contactos marcados a mano en la pantalla. Null/vacío = "los que resuelva la
/// agenda", que es el camino normal; con valor, manda lo que eligió el gestor —
/// revalidado igualmente contra la agenda real, no se confía en la UI.
/// </param>
/// <param name="Pendientes">
/// Lo que se pide sin vencimiento en el MISMO correo: documentos que faltan y «Sin confirmar» sin fecha. Va aparte de
/// <paramref name="DocumentoIds"/> (que sigue siendo lo que vence) y se revalida igual de duro contra la base
/// (<see cref="IPendientesDeReclamacionService"/>): un pedido que ya no es pendiente hace fallar el envío entero. Misma
/// autorización, mismo destinatario, mismo registro y mismo evento que la reclamación por vencimiento: no es otro flujo.
/// </param>
/// <param name="CorreosAdicionales">
/// Destinatarios que el gestor añade a mano, además de los contactos de la agenda (que siguen siendo obligatorios: al menos uno). No se
/// guardan en la agenda. Se validan aquí (formato, sin repetidos, tope), no en la UI — ver <see cref="DestinatariosExtraDeReclamacion"/>.
/// </param>
/// <param name="CorreosEnCopia">Direcciones en copia (CC) del mismo envío; mismas reglas que <paramref name="CorreosAdicionales"/>.</param>
[AreaDelEncargo("Reclamaciones")]
public record EnviarReclamacionCommand(
    Guid ClienteId,
    IReadOnlyList<Guid> DocumentoIds,
    Guid? CentroId = null,
    IReadOnlyList<Guid>? ContactoIdsSeleccionados = null,
    IReadOnlyList<PendienteSinFecha>? Pendientes = null,
    IReadOnlyList<string>? CorreosAdicionales = null,
    IReadOnlyList<string>? CorreosEnCopia = null) : ICommand<EnvioReclamacionResultado>
{
    internal static readonly Error ErrorCorreosDesactualizados = Error.Crear(
        "Reclamacion.ContactosDesactualizados",
        "Las direcciones han cambiado. Actualiza la lista y revisa los destinatarios antes de volver a enviar.");

    /// <summary>Centros elegidos para los plazos del Trabajador. Se intersectan con los visibles al enviar.</summary>
    public IReadOnlyList<Guid>? CentrosParaPlazos { get; init; }
    /// <summary>Direcciones de la agenda mostradas al confirmar. Los correos manuales viajan aparte.</summary>
    public IReadOnlyList<string>? CorreosConfirmados { get; init; }
    public IdiomaPreferido? IdiomaConfirmado { get; init; }
    public IReadOnlyList<PlazoReclamado>? PlazosConfirmados { get; init; }
}

public class EnviarReclamacionCommandHandler(
    IEmpresasQueryContext empresasContext,
    IDocumentosQueryContext documentosContext,
    ITrabajadoresQueryContext trabajadoresContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IAsignacionesQueryContext asignacionesContext,
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    Contactos.IResolucionDestinatariosAgendaService resolucionDestinatarios,
    IRegistroEnvioReclamacionService registroEnvio,
    IPendientesDeReclamacionService pendientesDeReclamacion)
    : IRequestHandler<EnviarReclamacionCommand, Result<EnvioReclamacionResultado>>
{
    public async Task<Result<EnvioReclamacionResultado>> Handle(EnviarReclamacionCommand request, CancellationToken cancellationToken)
    {
        var preparada = await PrepararAsync(request, cancellationToken);
        if (preparada.EsFallido)
            return Result.Fallo<EnvioReclamacionResultado>(preparada.Error);

        var p = preparada.Valor;
        var envio = await registroEnvio.EnviarYRegistrarAsync(
            new TitularReclamacion(p.TitularId, p.TitularRazonSocial, AmbitoAplicacion.Cliente),
            p.DocumentoIds, p.CorreosParaEnviar, p.Asunto, p.CuerpoHtml, cancellationToken, p.DocumentosQueFaltan, p.EnCopia, p.Plazos, p.Idioma);

        if (envio is EntregaParcialReclamacion parcial)
            return parcial;

        return envio.EsFallido
            ? Result.Fallo<EnvioReclamacionResultado>(envio.Error)
            : Result.Exito(new EnvioReclamacionResultado(p.DocumentoIds, p.CorreosParaEnviar, p.DocumentosQueFaltan.Count, p.EnCopia));
    }

    /// <summary>
    /// Todo lo que decide QUÉ se envía y A QUIÉN (acceso, ventana, todo o nada,
    /// agenda, asunto y cuerpo), sin enviar. Es la única implementación: el envío
    /// la usa en <see cref="Handle"/> y la vista previa
    /// (<c>PrepararVistaPreviaReclamacionCommand</c>) la llama tal cual, de modo que
    /// lo que se enseña antes de confirmar y lo que sale no pueden divergir.
    /// </summary>
    public async Task<Result<ReclamacionPreparada>> PrepararAsync(EnviarReclamacionCommand request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.TieneAccesoTotalAsync(cancellationToken))
        {
            var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
            if (clienteIdsVisibles is null || !clienteIdsVisibles.Contains(request.ClienteId))
                return Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.SinAcceso", "No tienes acceso a este Cliente."));
        }

        var cliente = await empresasContext.Empresas.FirstOrDefaultAsync(c => c.Id == request.ClienteId, cancellationToken);
        if (cliente is null)
            return Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.ClienteNoEncontrado", "No encontramos este Cliente."));

        var pedidos = request.Pendientes ?? [];
        if (request.DocumentoIds.Count == 0 && pedidos.Count == 0)
            return Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.SinDocumentos", "Selecciona al menos un documento a reclamar."));

        var idsSolicitados = request.DocumentoIds.Distinct().ToList();

        // Mismo alcance que ObtenerLoteReclamacionQuery (lo que no se ofrece no se envía):
        // un Id de documento de un Trabajador o de un Centro fuera del alcance visible
        // no es reclamable aunque se conozca su GUID, y falla con el mismo error que un
        // documento ya renovado, sin revelar que existe. null = rol sin restricción.
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);

        // Misma ventana que ObtenerLoteReclamacionQuery (3 meses, sin límite
        // inferior): un DocumentoId que la vista previa nunca habría ofrecido
        // no puede colarse aquí como "reclamable" solo porque llegó en la
        // petición.
        var hoy = DiaDeNegocio.Hoy();

        var idsParaPlazos = idsSolicitados.Concat(pedidos.Select(p => p.DocumentoId).OfType<Guid>()).Distinct().ToList();
        var documentos = documentosContext.Documentos.Operativos()
            .Where(d => idsParaPlazos.Contains(d.Id) && d.TrabajadorId != null)
            .Where(d => trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(d.TrabajadorId!.Value));
        var adelantos = await pendientesDeReclamacion.LeerAdelantosAsync(
            documentos, null, hoy, request.CentroId is { } centroPedido ? [centroPedido] : request.CentrosParaPlazos, cancellationToken);
        if (pedidos.Any(p => p.DocumentoId is { } id && adelantos.ParaClienteEmpresarial(id, cliente.Id) is not null))
            return Result.Fallo<ReclamacionPreparada>(PendientesDeReclamacionService.ErrorDesactualizados());

        var leidas = await (
            from documento in documentos.Reclamables(hoy, adelantos)
            where idsSolicitados.Contains(documento.Id)
            join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
            join tipoDocumento in TiposDocumentoReclamablesDeTrabajador.De(tiposDocumentoContext.TiposDocumento)
                on documento.TipoDocumentoId equals tipoDocumento.Id
            join asignacion in asignacionesContext.Asignaciones on trabajador.Id equals asignacion.TrabajadorId
            where asignacion.FechaBaja == null
            // Con un Centro elegido, el correo va a su agenda: la Asignación tiene que seguir viva ahí, no en otro del mismo Cliente.
            where request.CentroId == null || asignacion.CentroId == request.CentroId
            where centroIdsVisibles == null || centroIdsVisibles.Contains(asignacion.CentroId)
            join centro in centrosContext.Centros on asignacion.CentroId equals centro.Id
            where centro.ClienteId == request.ClienteId
            // P1-X2: un Centro sin gestión CAE no exige documentación, así que
            // tampoco da pie a reclamarla (ObtenerLoteReclamacion y
            // EnviarReclamacion comparten el filtro: lo que no se ofrece no se envía).
            where centro.GestionCae != ModalidadGestionCae.SinGestionCae
            select new
            {
                DocumentoId = documento.Id,
                TrabajadorNombre = trabajador.Nombre + " " + trabajador.Apellidos,
                TipoDocumentoId = tipoDocumento.Id,
                TipoDocumentoNombre = tipoDocumento.Nombre,
                documento.FechaVencimiento,
                documento.EstadoVigencia,
                documento.FechaEmision,
                documento.EsRenuncia
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        if (leidas.Any(f => adelantos.SeCorrigioTrasLeerElPlazo(f.DocumentoId, f.EstadoVigencia, f.FechaVencimiento, f.FechaEmision, f.EsRenuncia)))
            return Result.Fallo<ReclamacionPreparada>(ReclamacionPreparada.ErrorPlazosDesactualizados());

        var filas = leidas
            .Select(f =>
            {
                var centro = adelantos.ParaClienteEmpresarial(f.DocumentoId, cliente.Id);
                return new
                {
                    f.DocumentoId,
                    f.TrabajadorNombre,
                    f.TipoDocumentoId,
                    TipoDocumentoNombre = VentanaReclamacion.RotuloDocumento(f.TipoDocumentoNombre, centro),
                    CentroId = centro?.CentroId,
                    FechaVencimiento = centro?.Fecha ?? f.FechaVencimiento
                };
            })
            .Where(f => VentanaReclamacion.EsReclamable(f.FechaVencimiento, hoy))
            .ToList();

        if (idsSolicitados.Count > 0 && filas.Count == 0)
        {
            return Result.Fallo<ReclamacionPreparada>(Error.Crear(
                "Reclamacion.SinDocumentosValidos",
                "Ninguno de los documentos seleccionados sigue siendo reclamable para este Cliente — puede que ya se hayan renovado."));
        }

        // Todo o nada (revisión 2026-09-11): si algo de lo pedido ya no es
        // reclamable, el envío entero falla en vez de mandar solo lo que
        // sobrevivió — un tercero no puede recibir menos de lo que el Gestor
        // CAE vio y confirmó en la vista previa sin que nadie se entere.
        var idsEncontrados = filas.Select(f => f.DocumentoId).ToHashSet();
        if (idsSolicitados.Exists(id => !idsEncontrados.Contains(id)))
        {
            return Result.Fallo<ReclamacionPreparada>(Error.Crear(
                "Reclamacion.DocumentosDesactualizados",
                "Algunos de los documentos seleccionados ya no son reclamables — puede que se hayan renovado o hayan salido de la ventana de reclamación. Actualiza la vista antes de volver a intentarlo."));
        }

        // Lo que se pide sin vencimiento: se revalida contra la base con la misma regla que lo ofreció el lote (todo o nada).
        var pendientes = await pendientesDeReclamacion.ResolverParaClienteAsync(request.ClienteId, request.CentroId, pedidos, cancellationToken);
        if (pendientes.EsFallido)
            return Result.Fallo<ReclamacionPreparada>(pendientes.Error);

        // La agenda decide a quién se le pide cada documento. Ya no se usan los
        // usuarios de portal (decisión del usuario 2026-08-13): tener cuenta en
        // el portal no significa estar en el flujo documental — puede ser el
        // dueño de la empresa o un comercial.
        var resueltos = await resolucionDestinatarios.ResolverAsync(
            request.ClienteId, request.CentroId,
            filas.Select(f => f.TipoDocumentoId).Concat(pendientes.Valor.Select(p => p.TipoDocumentoId)).Distinct().ToList(),
            cancellationToken);

        // La selección manual se filtra CONTRA lo resuelto, no lo sustituye:
        // así un Id de contacto de otro cliente colado a mano no se convierte
        // en destinatario. Mismo "todo o nada" que con los documentos: un
        // contacto marcado en la vista previa que ya no resuelve la agenda
        // (se borró, cambió de tipo asignado) hace fallar el envío entero.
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
                "No hay ningún contacto en la agenda al que reclamar esta documentación — añade uno en la ficha del Cliente."));
        }

        // Las líneas con Documento son las que vencen y los «Sin confirmar»; los que faltan no tienen Documento y el registro
        // los guarda con su Tipo y su Trabajador (ReclamacionPreparada.DocumentosQueFaltan).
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
        var asunto = ConstruirAsunto(cliente.RazonSocial, idioma);
        var cuerpoHtml = ConstruirCuerpoHtml(
            cliente.RazonSocial, filas.Select(f => (f.TrabajadorNombre, f.TipoDocumentoNombre, f.FechaVencimiento!.Value)), pendientes.Valor, idioma);

        return new ReclamacionPreparada(
            request.ClienteId, cliente.RazonSocial, documentoIds, destinatarios,
            [.. resueltos.GroupBy(d => d.Email).Select(g => g.First())], asunto, cuerpoHtml, pendientes.Valor, extra.Valor)
        {
            ContactosDeAgenda = [.. resueltos],
            Idioma = idioma,
            Plazos = [.. filas.Select(f => new PlazoReclamado(f.DocumentoId, f.FechaVencimiento!.Value, f.CentroId))]
        }.ValidarPlazos(request.PlazosConfirmados);
    }

    /// <summary>Asunto del correo. Público para que la vista previa de la pestaña Reclamaciones muestre exactamente el que se enviará, sin copiarlo.</summary>
    public static string ConstruirAsunto(string razonSocialCliente, IdiomaPreferido idioma = IdiomaPreferido.Espanol) =>
        $"{Marca.Nombre} — {IdiomaReclamacion.Texto(idioma, "Asunto")} {razonSocialCliente}";

    /// <summary>Cuerpo HTML del correo (todo dato interpolado va codificado). Público por la misma razón que <see cref="ConstruirAsunto"/>.</summary>
    public static string ConstruirCuerpoHtml(
        string razonSocialCliente,
        IEnumerable<(string TrabajadorNombre, string TipoDocumentoNombre, DateOnly FechaVencimiento)> documentos,
        IReadOnlyList<DocumentoPendienteDto>? pendientes = null,
        IdiomaPreferido idioma = IdiomaPreferido.Espanol)
    {
        string Texto(string clave) => IdiomaReclamacion.Texto(idioma, clave);
        var builder = new StringBuilder();
        builder.Append("<p>").Append(Texto("Saludo")).Append(" ").Append(System.Net.WebUtility.HtmlEncode(razonSocialCliente)).Append(",</p>");

        var lista = documentos.ToList();
        // Con pendientes y sin nada que venza, la sección de vencimientos sobra; sin pendientes sale como siempre (aunque esté vacía).
        if (lista.Count > 0 || pendientes is not { Count: > 0 })
        {
            builder.Append("<p>").Append(Texto("Vencen")).Append("</p>");
            builder.Append("<table style=\"border-collapse:collapse;width:100%\"><caption>").Append(IdiomaReclamacion.Cantidad(idioma, lista.Count)).Append("</caption><thead><tr>")
                .Append("<th style=\"text-align:left;border-bottom:1px solid #ccc;padding:4px\">").Append(Texto("Trabajador")).Append("</th>")
                .Append("<th style=\"text-align:left;border-bottom:1px solid #ccc;padding:4px\">").Append(Texto("Documento")).Append("</th>")
                .Append("<th style=\"text-align:left;border-bottom:1px solid #ccc;padding:4px\">").Append(Texto("Vencimiento")).Append("</th>")
                .Append("</tr></thead><tbody>");

            foreach (var (trabajadorNombre, tipoDocumentoNombre, fechaVencimiento) in lista.OrderBy(d => d.FechaVencimiento)
                     .ThenBy(d => d.TrabajadorNombre, StringComparer.Ordinal)
                     .ThenBy(d => d.TipoDocumentoNombre, StringComparer.Ordinal))
            {
                builder.Append("<tr>")
                    .Append("<td style=\"padding:4px\">").Append(System.Net.WebUtility.HtmlEncode(trabajadorNombre)).Append("</td>")
                    .Append("<td style=\"padding:4px\">").Append(System.Net.WebUtility.HtmlEncode(tipoDocumentoNombre)).Append("</td>")
                    .Append("<td style=\"padding:4px\">").Append(fechaVencimiento.ToString("dd/MM/yyyy", IdiomaReclamacion.Cultura(idioma))).Append("</td>")
                    .Append("</tr>");
            }

            builder.Append("</tbody></table>");
        }

        CorreoReclamacionPendientes.Anexar(builder, pendientes ?? [], conTrabajador: true, idioma);
        builder.Append("<p>").Append(Texto("Gracias")).Append("</p>");
        return builder.ToString();
    }
}
