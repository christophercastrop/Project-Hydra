using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using MediatR;

namespace CaeManager.Application.Documentos.Commands.VolverAAnalizarListado;

/// <summary>
/// Vuelve a pedir el análisis de un listado de personal cuando el último falló. Exige lo mismo que renovar ese Documento, que
/// es lo otro que lanza el análisis. Si ya hay uno en marcha no pide otro, y dos peticiones a la vez chocan en el guardado
/// (<see cref="TrabajoAnalisisDocumento.VolverAPedir"/>): nunca hay dos lecturas de pago por una petición repetida.
/// </summary>
[AreaDelEncargo("Documentos")]
public record VolverAAnalizarListadoCommand(Guid DocumentoId) : ICommand;

public class VolverAAnalizarListadoCommandHandler(
    IDocumentoRepository documentos, ITrabajoAnalisisDocumentoRepository colaAnalisis,
    IAlcanceDatosService alcanceDatos, IEmpresasQueryContext empresasContext, ITiposDocumentoQueryContext tiposDocumentoContext, ITrabajadoresQueryContext trabajadoresContext,
    IInstruccionTratamientoIaService instruccionTratamientoIa, IReservaLecturasIa lecturasIa, ITenantActual tenantActual,
    ICurrentUserService currentUserService, IUnitOfWork unitOfWork)
    : IRequestHandler<VolverAAnalizarListadoCommand, Result>
{
    public async Task<Result> Handle(VolverAAnalizarListadoCommand request, CancellationToken cancellationToken)
    {
        // Sin rastrear: el contexto del circuito puede tener el Documento de antes de que otra persona lo renovara.
        var documento = await documentos.ObtenerIncluidoEliminadoSinRastrearAsync(request.DocumentoId, tenantActual.TenantId, cancellationToken);
        // La misma puerta que renovar un Documento de Empresa (DocumentoVisibleAsync): alcance de gestión, no de lectura.
        if (documento is not { EstaEliminado: false, EmpresaId: { } empresaId } || !await alcanceDatos.EmpresaParaGestionVisibleAsync(empresaId, cancellationToken))
            return Result.Fallo(Error.Crear("Documento.NoEncontrado", "No encontramos este documento."));

        if (!DocumentoOperativo.Es(documento))
            return Result.Fallo(DocumentoEnHistorial.NuevoError());

        var trabajos = await colaAnalisis.ObtenerPorDocumentosAsync(
            [documento.Id], TipoAnalisisDocumento.DeteccionTrabajadores, cancellationToken);
        if (trabajos.Any(t => t.Estado is EstadoTrabajoAnalisisDocumento.Pendiente or EstadoTrabajoAnalisisDocumento.Procesando))
            return Result.Fallo(Error.Crear("AnalisisPersonal.EnMarcha", "Este listado ya se está analizando."));

        if (trabajos.FirstOrDefault() is not { Estado: EstadoTrabajoAnalisisDocumento.Fallido } fallido)
            return Result.Fallo(Error.Crear("AnalisisPersonal.SinFallo", "El último análisis de este listado no falló: no hay nada que repetir."));

        if (string.IsNullOrWhiteSpace(documento.ArchivoUrl) || SeguimientoReintentosAnalisisIa.FalloDefinitivamente(fallido))
            return Result.Fallo(Error.Crear(
                "AnalisisPersonal.ArchivoIlegible", "Este archivo no se puede leer y repetirlo daría lo mismo: renueva el documento con otro archivo."));

        if (tenantActual.TenantId is not { } tenantId || !await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return Result.Fallo(Error.Crear("AnalisisPersonal.NoPermitido", "El tratamiento con IA no está habilitado: este listado no se puede analizar."));

        if (await CondicionesDeteccionTrabajadores.MotivoParaNoLeerAsync(
                documento, await empresasContext.ClientesVinculadosAsync(empresaId, cancellationToken),
                tiposDocumentoContext, trabajadoresContext, cancellationToken) is { } motivo)
            return Result.Fallo(Error.Crear("AnalisisPersonal.NoPermitido", motivo));

        // Se dice ahora en vez de encolarlo para que falle. Sin cupo en el Tenant se encola igual: puede bastar el parser local, que
        // no gasta lecturas, y si no, el análisis espera su turno.
        if (await lecturasIa.LimiteDelDocumentoAsync(documento.Id, cancellationToken) is { } limite)
            return Result.Fallo(limite);

        fallido.VolverAPedir(await currentUserService.ObtenerUsuarioActualIdAsync());
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
