using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresaEmpleadora;

/// <summary>
/// Envía el lote de «Gestionar» de documentos de Trabajador a la Empresa que los emplea (decisión de Chris, 2026-10-18): al
/// contacto de reclamación de la Delegación (<paramref name="DelegacionEmpresaId"/>) o, sin ella, a la agenda de la Empresa.
/// Hermano de <see cref="EnviarReclamacionCommand"/> (el mismo lote, dirigido al Cliente del Centro) y con sus mismas reglas:
/// lo que se ofrece es lo que se acepta (misma ventana, Asignación activa, Centro con gestión CAE y alcance visible, con
/// <see cref="AsignacionesReclamables"/>; Tipo de Documento de ámbito Trabajador; ningún voluntario inactivo, con
/// <c>ActividadVoluntarios</c>, como la Semana y el Mes), todo o nada, la selección manual de destinatarios se filtra contra lo resuelto y nada sale sin que el Gestor CAE lo confirme
/// en pantalla. La cola común —buzón, envío, registro y evento— es <see cref="IRegistroEnvioReclamacionService"/>.
///
/// <para>
/// <b>Cartera.</b> Escribir el historial y mandar un correo en nombre del Tenant sobre una Empresa es operar sobre ella: la
/// puerta es <see cref="AlcanceDatosServiceExtensions.EmpresaParaGestionVisibleAsync"/> (Asignación de Cartera), antes de
/// leer nada. Cada línea pedida tiene que ser de un Trabajador de esa Empresa que caiga en ese mismo lote.
/// </para>
/// </summary>
/// <param name="DelegacionEmpresaId">La Delegación del lote; null = el lote que va a la agenda de la Empresa.</param>
/// <param name="DocumentoIds">
/// Documentos de Trabajadores de esta Empresa y, en la reclamación por acceso (decisión de Chris, 2026-10-19), también de
/// la propia Empresa, que viajan en el mismo correo. Los de la Empresa se revalidan con la regla de
/// <c>EnviarReclamacionEmpresaCommand</c> (de esta Empresa, de ámbito Empresa, dentro de la ventana); un pendiente sin
/// Trabajador, con <c>ResolverParaEmpresaAsync</c>. Todo o nada.
/// </param>
[AreaDelEncargo("Reclamaciones")]
public record EnviarReclamacionEmpresaEmpleadoraCommand(
    Guid EmpresaId,
    Guid? DelegacionEmpresaId,
    IReadOnlyList<Guid> DocumentoIds,
    IReadOnlyList<Guid>? ContactoIdsSeleccionados = null,
    IReadOnlyList<PendienteSinFecha>? Pendientes = null,
    IReadOnlyList<string>? CorreosAdicionales = null,
    IReadOnlyList<string>? CorreosEnCopia = null) : ICommand<EnvioReclamacionResultado>
{
    /// <summary>Centros elegidos para los plazos del Trabajador y de la Empresa. Se intersectan con los visibles al enviar.</summary>
    public IReadOnlyList<Guid>? CentrosParaPlazos { get; init; }
    /// <summary>Direcciones de la agenda mostradas al confirmar. Los correos manuales viajan aparte.</summary>
    public IReadOnlyList<string>? CorreosConfirmados { get; init; }
    public IdiomaPreferido? IdiomaConfirmado { get; init; }
    public IReadOnlyList<PlazoReclamado>? PlazosConfirmados { get; init; }
}

public class EnviarReclamacionEmpresaEmpleadoraCommandHandler(
    IEmpresasQueryContext empresasContext,
    IDocumentosQueryContext documentosContext,
    ITrabajadoresQueryContext trabajadoresContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IAsignacionesQueryContext asignacionesContext,
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    ReclamacionEmpresaEmpleadoraService empresaEmpleadora,
    IRegistroEnvioReclamacionService registroEnvio,
    IPendientesDeReclamacionService pendientesDeReclamacion)
    : IRequestHandler<EnviarReclamacionEmpresaEmpleadoraCommand, Result<EnvioReclamacionResultado>>
{
    public async Task<Result<EnvioReclamacionResultado>> Handle(EnviarReclamacionEmpresaEmpleadoraCommand request, CancellationToken cancellationToken)
    {
        var preparada = await PrepararAsync(request, cancellationToken);
        if (preparada.EsFallido)
            return Result.Fallo<EnvioReclamacionResultado>(preparada.Error);

        var p = preparada.Valor;
        var envio = await registroEnvio.EnviarYRegistrarAsync(
            new TitularReclamacion(p.TitularId, p.TitularRazonSocial, AmbitoAplicacion.Empresa, DocumentosDeTrabajadores: true),
            p.DocumentoIds, p.CorreosParaEnviar, p.Asunto, p.CuerpoHtml, cancellationToken, p.DocumentosQueFaltan, p.EnCopia, p.Plazos, p.Idioma);

        if (envio is EntregaParcialReclamacion parcial)
            return parcial;

        return envio.EsFallido
            ? Result.Fallo<EnvioReclamacionResultado>(envio.Error)
            : Result.Exito(new EnvioReclamacionResultado(p.DocumentoIds, p.CorreosParaEnviar, p.DocumentosQueFaltan.Count, p.EnCopia));
    }

    /// <summary>Lo que dice la columna «Trabajador» del correo en una fila de documentos de la propia Empresa.</summary>
    public const string RotuloEmpresa = "Empresa";

    private static Error ErrorDocumentosDesactualizados() => Error.Crear(
        "Reclamacion.DocumentosDesactualizados",
        "Algunos de los documentos seleccionados ya no son reclamables a esta empresa — puede que se hayan renovado, que el trabajador haya cambiado de delegación o que hayan salido de la ventana de reclamación. Actualiza la vista antes de volver a intentarlo.");

    /// <summary>Decide qué se envía y a quién, sin enviar: misma idea que <c>EnviarReclamacionCommandHandler.PrepararAsync</c>.</summary>
    public async Task<Result<ReclamacionPreparada>> PrepararAsync(EnviarReclamacionEmpresaEmpleadoraCommand request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.EmpresaParaGestionVisibleAsync(request.EmpresaId, cancellationToken))
            return Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.SinAcceso", "No tienes acceso a esta empresa."));

        var empresa = await empresasContext.Empresas.FirstOrDefaultAsync(e => e.Id == request.EmpresaId, cancellationToken);
        if (empresa is null)
            return Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.EmpresaNoEncontrada", "No encontramos esta empresa."));

        var todosLosPedidos = request.Pendientes ?? [];
        if (request.DocumentoIds.Count == 0 && todosLosPedidos.Count == 0)
            return Result.Fallo<ReclamacionPreparada>(Error.Crear("Reclamacion.SinDocumentos", "Selecciona al menos un documento a reclamar."));

        // Reclamación por acceso: lo de la propia Empresa (sin Trabajador) se separa y se revalida con su propia regla.
        // Un «Ausente» de la Empresa no trae Trabajador; un «Sin confirmar» se reconoce por su Documento, que es de la Empresa.
        var sinConfirmarIds = todosLosPedidos.Where(p => p.DocumentoId is not null).Select(p => p.DocumentoId!.Value).ToList();
        var sinConfirmarDeEmpresa = sinConfirmarIds.Count == 0 ? [] : (await documentosContext.Documentos.Operativos()
            .Where(d => sinConfirmarIds.Contains(d.Id) && d.TrabajadorId == null && d.EmpresaId == request.EmpresaId)
            .Select(d => d.Id).ToListAsync(cancellationToken)).ToHashSet();
        var pedidosEmpresa = todosLosPedidos
            .Where(p => p.DocumentoId is { } id ? sinConfirmarDeEmpresa.Contains(id) : p.TrabajadorId is null)
            .ToList();
        var pedidos = todosLosPedidos.Except(pedidosEmpresa).ToList();
        var todosLosIds = request.DocumentoIds.Distinct().ToList();
        var hoy = DiaDeNegocio.Hoy();
        var trabajadorIdsDelLote = await empresaEmpleadora.TrabajadoresDelDestinoAsync(request.EmpresaId, request.DelegacionEmpresaId, cancellationToken);
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var idsParaPlazos = todosLosIds.Concat(sinConfirmarIds).Distinct().ToList();
        var documentos = documentosContext.Documentos.Operativos().Where(d => idsParaPlazos.Contains(d.Id));
        var deEmpresa = documentos.Where(d => d.EmpresaId == request.EmpresaId && d.TrabajadorId == null);
        var deTrabajador = documentos
            .Where(d => d.TrabajadorId != null && trabajadorIdsDelLote.Contains(d.TrabajadorId!.Value))
            .Where(d => trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(d.TrabajadorId!.Value));
        var adelantos = await pendientesDeReclamacion.LeerAdelantosAsync(
            deTrabajador, deEmpresa, hoy, request.CentrosParaPlazos, cancellationToken);

        if (sinConfirmarIds.Any(adelantos.ContainsKey))
            return Result.Fallo<ReclamacionPreparada>(PendientesDeReclamacionService.ErrorDesactualizados());

        var filasEmpresa = await (
                from documento in deEmpresa.Reclamables(hoy, adelantos)
                where todosLosIds.Contains(documento.Id)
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
        if (filasEmpresa.Any(f => adelantos.SeCorrigioTrasLeerElPlazo(f.DocumentoId, f.EstadoVigencia, f.FechaVencimiento, f.FechaEmision, f.EsRenuncia)))
            return Result.Fallo<ReclamacionPreparada>(ReclamacionPreparada.ErrorPlazosDesactualizados());
        var idsEmpresa = filasEmpresa.Select(f => f.DocumentoId).ToHashSet();

        var idsSolicitados = todosLosIds.Where(id => !idsEmpresa.Contains(id)).ToList();

        // Mismo alcance y misma ventana que el lote (ObtenerLoteReclamacionQuery): un Id fuera de ellos falla igual que uno
        // ya renovado, sin decir que existe. Los voluntarios inactivos ya no están en trabajadorIdsDelLote
        // (TrabajadoresDelDestinoAsync), con la regla de la Semana y el Mes; y solo viajan documentos de un Tipo de ámbito
        // Trabajador, con la misma regla que el lote y sus pendientes (TiposDocumentoReclamablesDeTrabajador).
        var trabajadorIdsConAsignacion = await VentanaReclamacion.TrabajadorIdsConAsignacionReclamableAsync(
            asignacionesContext, centrosContext, alcanceDatos, cancellationToken);

        var filas = (await (
                from documento in deTrabajador.Reclamables(hoy, adelantos)
                where idsSolicitados.Contains(documento.Id)
                join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
                join tipoDocumento in TiposDocumentoReclamablesDeTrabajador.De(tiposDocumentoContext.TiposDocumento)
                    on documento.TipoDocumentoId equals tipoDocumento.Id
                where trabajadorIdsConAsignacion.Contains(trabajador.Id)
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
                .ToListAsync(cancellationToken))
            .DistinctBy(f => f.DocumentoId)
            .ToList();
        if (filas.Any(f => adelantos.SeCorrigioTrasLeerElPlazo(f.DocumentoId, f.EstadoVigencia, f.FechaVencimiento, f.FechaEmision, f.EsRenuncia)))
            return Result.Fallo<ReclamacionPreparada>(ReclamacionPreparada.ErrorPlazosDesactualizados());

        var idsEncontrados = filas.Select(f => f.DocumentoId).ToHashSet();
        if (idsSolicitados.Exists(id => !idsEncontrados.Contains(id)))
        {
            return Result.Fallo<ReclamacionPreparada>(ErrorDocumentosDesactualizados());
        }

        // Lo que se pide sin vencimiento: la misma regla que lo ofreció, acotada a los Trabajadores de este lote (todo o nada).
        IReadOnlyList<DocumentoPendienteDto> pendientes = [];
        if (pedidos.Count > 0)
        {
            if (!PendientesDeReclamacionService.PedidosBienFormados(pedidos, conTrabajador: true) || trabajadorIdsDelLote.Count == 0)
                return Result.Fallo<ReclamacionPreparada>(PendientesDeReclamacionService.ErrorDesactualizados());

            var disponibles = await pendientesDeReclamacion.ListarParaClientesAsync(
                centroId: null, clienteId: null, trabajadorIdsDelLote, tipoDocumentoIds: null, cancellationToken);
            var emparejados = PendientesDeReclamacionService.Emparejar(pedidos, disponibles.SelectMany(l => l.Pendientes));
            if (emparejados.EsFallido)
                return Result.Fallo<ReclamacionPreparada>(emparejados.Error);
            pendientes = emparejados.Valor;
        }

        // Este comando reclama a la Empresa por sus Trabajadores: si tras validar no queda ninguna fila ni pendiente de
        // Trabajador (solo lo de la Empresa), no es de este lote; eso va por EnviarReclamacionEmpresaCommand.
        if (filas.Count == 0 && pendientes.Count == 0)
            return Result.Fallo<ReclamacionPreparada>(ErrorDocumentosDesactualizados());

        IReadOnlyList<DocumentoPendienteDto> pendientesEmpresa = [];
        if (pedidosEmpresa.Count > 0)
        {
            if (pedidosEmpresa.Any(p => p.TrabajadorId is not null))
                return Result.Fallo<ReclamacionPreparada>(PendientesDeReclamacionService.ErrorDesactualizados());
            var resueltosEmpresa = await pendientesDeReclamacion.ResolverParaEmpresaAsync(request.EmpresaId, pedidosEmpresa, cancellationToken);
            if (resueltosEmpresa.EsFallido)
                return Result.Fallo<ReclamacionPreparada>(resueltosEmpresa.Error);
            pendientesEmpresa = [.. resueltosEmpresa.Valor.Select(p => p with { TrabajadorNombre = RotuloEmpresa })];
        }

        var destino = await empresaEmpleadora.ResolverDestinoAsync(
            request.EmpresaId, request.DelegacionEmpresaId,
            filas.Select(f => f.TipoDocumentoId).Concat(pendientes.Select(p => p.TipoDocumentoId))
                .Concat(filasEmpresa.Select(f => f.TipoDocumentoId)).Concat(pendientesEmpresa.Select(p => p.TipoDocumentoId))
                .Distinct().ToList(),
            cancellationToken);
        if (destino.EsFallido)
            return Result.Fallo<ReclamacionPreparada>(destino.Error);

        var resueltos = destino.Valor.Destinatarios;
        if (request.ContactoIdsSeleccionados is { Count: > 0 } seleccionados)
        {
            var contactoIdsResueltos = resueltos.Select(d => d.ContactoId).ToHashSet();
            if (seleccionados.Any(id => !contactoIdsResueltos.Contains(id)))
            {
                return Result.Fallo<ReclamacionPreparada>(Error.Crear(
                    "Reclamacion.ContactosDesactualizados",
                    "Alguno de los contactos seleccionados ya no es a quien se reclama esta documentación. Actualiza la vista antes de volver a intentarlo."));
            }

            resueltos = [.. resueltos.Where(d => seleccionados.Contains(d.ContactoId))];
        }

        if (resueltos.Count == 0)
        {
            return Result.Fallo<ReclamacionPreparada>(Error.Crear(
                "Reclamacion.SinDestinatario",
                "No hay a quién reclamar esta documentación: añade un contacto de reclamación a la delegación o un contacto en la ficha de la empresa."));
        }

        pendientes = [.. pendientes, .. pendientesEmpresa];
        var documentoIds = filas.Select(f => f.DocumentoId)
            .Concat(filasEmpresa.Select(f => f.DocumentoId))
            .Concat(pendientes.Where(p => p.DocumentoId is not null).Select(p => p.DocumentoId!.Value))
            .Distinct().ToList();
        var destinatarios = resueltos.Select(d => d.Email).Distinct().ToList();
        if (request.CorreosConfirmados is { } confirmados && !confirmados.ToHashSet(StringComparer.Ordinal).SetEquals(destinatarios))
            return Result.Fallo<ReclamacionPreparada>(EnviarReclamacionCommand.ErrorCorreosDesactualizados);

        var extra = DestinatariosExtraDeReclamacion.Resolver(request.CorreosAdicionales, request.CorreosEnCopia, destinatarios);
        if (extra.EsFallido)
            return Result.Fallo<ReclamacionPreparada>(extra.Error);

        var saludo = destino.Valor.Destino.DelegacionEmpresaNombre is { } delegacion ? $"{empresa.RazonSocial} ({delegacion})" : empresa.RazonSocial;
        var idioma = IdiomaReclamacion.DelGrupo(resueltos);
        if (request.IdiomaConfirmado is { } confirmado && confirmado != idioma)
            return Result.Fallo<ReclamacionPreparada>(ReclamacionPreparada.ErrorIdiomaDesactualizado());
        var asunto = EnviarReclamacionCommandHandler.ConstruirAsunto(empresa.RazonSocial, idioma);
        (string Nombre, string Tipo, PlazoReclamado Plazo) Linea(Guid id, string nombre, string tipo, DateOnly? propia)
        {
            var centro = adelantos.ParaEmpresa(id);
            var plazo = new PlazoReclamado(id, centro?.Fecha ?? propia!.Value, centro?.CentroId);
            return (nombre, VentanaReclamacion.RotuloDocumento(tipo, centro), plazo);
        }

        var lineas = filas.Select(f => Linea(f.DocumentoId, f.TrabajadorNombre, f.TipoDocumentoNombre, f.FechaVencimiento))
            .Concat(filasEmpresa.Select(f => Linea(f.DocumentoId, RotuloEmpresa, f.TipoDocumentoNombre, f.FechaVencimiento)))
            .ToList();
        var cuerpoHtml = EnviarReclamacionCommandHandler.ConstruirCuerpoHtml(
            saludo, lineas.Select(l => (l.Nombre, l.Tipo, l.Plazo.Fecha)), pendientes, idioma);

        return new ReclamacionPreparada(
            request.EmpresaId, empresa.RazonSocial, documentoIds, destinatarios,
            [.. resueltos.GroupBy(d => d.Email).Select(g => g.First())], asunto, cuerpoHtml, pendientes, extra.Valor,
            destino.Valor.Destino)
        {
            ContactosDeAgenda = [.. resueltos],
            Idioma = idioma,
            Plazos = [.. lineas.Select(l => l.Plazo)]
        }.ValidarPlazos(request.PlazosConfirmados);
    }
}
