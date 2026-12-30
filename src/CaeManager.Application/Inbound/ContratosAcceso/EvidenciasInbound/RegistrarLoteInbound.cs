using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

public partial class RegistrarVeredictoInboundCommandHandler
{
    private async Task<Result<Guid>> RegistrarLoteAsync(
        RegistrarVeredictoInboundCommand request, LoteValidacionInbound lote, CancellationToken ct)
    {
        var denegado = Result.Fallo<Guid>(VeredictoInboundErrores.LoteNoAdmitido);
        if (request.Revision != default || acreditacion is null || proteccion is null || request.Rechazo is not null || !lote.OriginalRevisado
            || lote.Grupo?.Contratos is not { Count: > 0 and <= AcreditacionLoteInbound.Maximo } seleccion
            || proteccion.LeerApertura(lote.Apertura) is not { } apertura
            || apertura.ContratoId != request.ContratoAccesoId || apertura.DocumentoId != request.DocumentoOrigenId
            || request.Visualizacion?.Corresponde(apertura.UsuarioId, apertura.DocumentoId, apertura.Huella) != true
            || apertura.UsuarioId != await currentUser.ObtenerUsuarioActualIdAsync())
            return denegado;

        var contratos = seleccion.ToArray();
        if (!contratos.Contains(apertura.ContratoId) || contratos.Distinct().Count() != contratos.Length)
            return denegado;

        // Las lecturas que dejan traza requieren autocommit. Cada contrato pasa por la preparación individual.
        // Los veredictos ya resueltos se leen para todos antes de la primera: preparar cada contrato abre el original y tarda.
        var resueltos = await ResueltosAsync(contratos, apertura.DocumentoId, ct);
        var preparados = new Dictionary<Guid, OriginalPreparado>();
        foreach (var id in contratos)
        {
            var resultado = await PrepararAsync(request with { ContratoAccesoId = id }, ct, resueltos);
            if (resultado.EsFallido)
                return Result.Fallo<Guid>(resultado.Error);
            var original = resultado.Valor;
            if (original.UsuarioId != apertura.UsuarioId || original.Huella != apertura.Huella
                || original.Documento.TrabajadorId != lote.Grupo.TrabajadorId || original.Archivo.DocumentoId != apertura.DocumentoId)
                return denegado;
            preparados.Add(id, original);
        }

        var comun = preparados[apertura.ContratoId];
        var sello = await currentUser.ObtenerHuellaSelloDeLaSesionAsync();
        return await serializacionFechas.EjecutarAsync<Result<Guid>>(apertura.ContratoId, apertura.DocumentoId,
            comun.Archivo.ArchivoUrl, ComprobarCarteraAsync, async (listado, bloqueado, dentro) =>
            {
                if (listado is null || bloqueado is null)
                    return Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);
                // Todos los destinos comparten el mismo original y Trabajador. Un solo bloqueo
                // protege el lote completo, también si la ficha cambió durante la preparación.
                if (!await serializacionFechas.CotejarNumeroVistoAsync(request.IdentidadVista, comun.TenantOrigen,
                    apertura.ContratoId, lote.Grupo.TrabajadorId, listado, dentro, preparados.Values.Select(p => p.Documento)))
                    return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));

                // El número ya se cotejó normalizado. Todos los demás datos deben seguir siendo idénticos.
                bool MismoOriginal(DocumentoInboundDto documento) =>
                    (documento with { TrabajadorDni = comun.Documento.TrabajadorDni }) == comun.Documento;
                if (!MismoOriginal(listado) || preparados.Values.Any(p => p.Archivo != comun.Archivo || !MismoOriginal(p.Documento)))
                    return denegado;

                // La misma correspondencia única que en la cola. El requisito y su plantilla los acredita B-26.
                var tipos = await tiposContext.TiposDocumento
                    .Where(t => !t.Archivado && t.AmbitoAplicacion == AmbitoAplicacion.Trabajador)
                    .Select(t => new { t.Id, t.Nombre, t.SoloConclusionAptitud }).ToListAsync(dentro);
                var candidatos = tipos.Where(t => NombreTipoDocumento.Corresponden(t.Nombre, listado.TipoDocumentoNombre)).ToArray();
                if (candidatos.Length != 1 || candidatos[0].Id != request.TipoDocumentoId || candidatos[0].SoloConclusionAptitud)
                    return denegado;

                var elementos = new List<ElementoLoteValidacionInbound>();
                foreach (var id in contratos)
                {
                    var contrato = await contratosContext.ContratosAcceso.Where(c => c.Id == id)
                        .Select(c => new { c.TenantId, c.CentroId, c.TenantContratistaId }).SingleOrDefaultAsync(dentro);
                    if (contrato is null || contrato.TenantContratistaId != comun.TenantOrigen
                        || await lector.AutorizacionDelContratoAsync(id, dentro) is not { VigenteHoy: true })
                        return Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);

                    var fechas = id == apertura.ContratoId ? bloqueado
                        : await serializacionFechas.BloquearAsync(id, apertura.DocumentoId, comun.Archivo.ArchivoUrl, dentro);
                    if (fechas is null)
                        return Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);
                    var documento = preparados[id].Documento;
                    if (!fechas.ArchivoCoincide || !fechas.CoincidenCon(documento)
                        || !request.FechasVistas.CoincidenCon(fechas.FechaEmision, fechas.FechaVencimiento))
                        return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));

                    if (documento.SubidoPorQuienLee || documento.SoloConclusionAptitud
                        || !await TiposPedidosInbound.AdmiteDecisionAsync(contratosContext, plantillasContext, tiposContext,
                            id, documento, request.TipoDocumentoId, DiaDeNegocio.Hoy(reloj), dentro))
                        return denegado;
                    if (await ErrorDelParAsync(request with { ContratoAccesoId = id }, documento.SubidoUtc,
                            resueltos, dentro) is { } error)
                        return Result.Fallo<Guid>(error);

                    var elemento = new ElementoLoteValidacionInbound(contrato.TenantId, contrato.CentroId, id,
                        documento.DocumentoId, documento.TrabajadorId, request.TipoDocumentoId);
                    var datos = await acreditacion.ObtenerAsync(elemento, dentro);
                    if (datos is null || !datos.Admite(elemento) || datos.HuellaOriginal != apertura.Huella
                        || datos.PlantillaId != lote.Grupo.PlantillaId || datos.RequisitoId != lote.Grupo.RequisitoId)
                        return denegado;
                    elementos.Add(elemento);
                }

                if (!ReglaLoteValidacionInbound.EsLoteValido(elementos))
                    return denegado;
                try
                {
                    var contenido = await OriginalesInbound.LeerAsync(almacenOriginales, comun.Archivo, dentro);
                    if (Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant() != apertura.Huella)
                        return Result.Fallo<Guid>(VeredictoInboundErrores.OriginalCambiado);
                }
                catch (Exception error) when (AperturaDeArchivo.NoLlegoAAbrirse(error))
                {
                    return Result.Fallo<Guid>(EvidenciaInboundErrores.OriginalSinArchivo);
                }

                var ahora = reloj.GetUtcNow().UtcDateTime;
                var filas = new List<VeredictoInbound>();
                foreach (var elemento in elementos)
                {
                    var objeto = new VeredictoInbound.Objeto(elemento.ContratoAccesoId, comun.TenantOrigen,
                        apertura.DocumentoId, apertura.Huella, request.TipoDocumentoId, bloqueado.FechaEmision, bloqueado.FechaVencimiento);
                    var fila = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Lote, apertura.UsuarioId, ahora, selloAutorSha256: sello);
                    await veredictos.AgregarAsync(fila, dentro);
                    filas.Add(fila);
                }
                var comprobante = proteccion.Proteger(new ConjuntoVeredictosInbound(
                    apertura.UsuarioId, elementos[0].TenantTceId, filas.Select(f => f.Id).ToArray()));
                await unitOfWork.SaveChangesAsync(dentro);
                return new ResultadoLoteInbound(filas[0].Id, comprobante, filas[0].EfectivoDesdeUtc);
            }, ct);

        async Task<Result<Guid>?> ComprobarCarteraAsync(CancellationToken token)
        {
            foreach (var id in contratos)
            {
                if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, token)
                    || await currentUser.ObtenerUsuarioActualIdAsync() != apertura.UsuarioId
                    || await GuardaD12.HayImpersonacionAsync(actorAuditoria)
                    || !await LecturaInboundAutoridad.PuedeLeerAsync(id, contratosContext, alcanceDatos, currentUser, token)
                    || !await RecepcionDelCentro.AbiertaAsync(id, contratosContext, token))
                    return Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);
            }
            return null;
        }
    }
}
