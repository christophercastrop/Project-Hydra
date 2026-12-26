using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Commands.RestaurarCentro;

/// <summary>Fase D ("Deshacer al eliminar") — ver RestaurarClienteCommand para el razonamiento completo del IgnoreQueryFilters()+TenantId.</summary>
[AreaDelEncargo("Centros")]
public record RestaurarCentroCommand(Guid Id) : ICommand;

public class RestaurarCentroCommandHandler(
    ICentrosQueryContext centrosContext, ITenantActual tenantActual,
    IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    IAltaAcreditacionesPlataformaService altaAcreditaciones, ISerializacionAltasAcreditacionEmpresa serializacionAltas,
    ICentroRepository centroRepositorio, IInvalidadorAlcance invalidadorAlcance,
    IEmpresasQueryContext empresasContext, ILimiteEmpresaPropia empresaPropia)
    : IRequestHandler<RestaurarCentroCommand, Result>
{
    /// <summary>
    /// Un Centro restaurado vuelve a ser un Centro de su Empresa: sus accesos de plataforma, que la baja no tocó, reciben
    /// los Documentos de Empresa que el Centro exige (regla A-1), también los creados mientras estaba eliminado. Se
    /// serializa con el alta de un Documento de Empresa (ver <see cref="ISerializacionAltasAcreditacionEmpresa"/>), y el
    /// Centro se lee y se restaura bajo el candado. Un Centro propio toma además, después de ese, el de Empresa propia (ver
    /// <see cref="CentroPropio"/>): mientras estaba eliminado pudo crearse otro con su nombre o darse de baja su Empresa.
    /// </summary>
    public async Task<Result> Handle(RestaurarCentroCommand request, CancellationToken cancellationToken) =>
        await serializacionAltas.EjecutarAsync(ct => RestaurarAsync(request, ct), cancellationToken);

    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Centros.Recursos.ErroresCentro", typeof(RestaurarCentroCommandHandler).Assembly);

    private static Error NoEncontrado => Error.Crear("Centro.NoEncontrado", "No encontramos este centro eliminado.");

    private async Task<Result> RestaurarAsync(RestaurarCentroCommand request, CancellationToken cancellationToken)
    {
        if (await ObtenerRestaurableAsync(request.Id, cancellationToken) is not { } centro)
            return Result.Fallo(NoEncontrado);

        if (await CentroPropio.TitularAsync(empresasContext, centro, cancellationToken) is null)
        {
            if (await CentroPropio.HayEmpresaDeBajaAsync(empresasContext, centro, cancellationToken))
                return Result.Fallo(Error.Crear("Centro.EmpresaDadaDeBaja", Textos.GetString("EmpresaDadaDeBaja")!));
            if (await CentroPropio.NombreOcupadoAsync(centroRepositorio, centro, centro.Nombre, cancellationToken))
                return Result.Fallo(Error.Crear("Centro.NombreDuplicado", Textos.GetString("NombreDuplicado")!));
            return await RestaurarAsync(centro, cancellationToken);
        }

        return await empresaPropia.SerializarAsync(async ct =>
        {
            if (await ObtenerRestaurableAsync(request.Id, ct) is not { } actual)
                return Result.Fallo(NoEncontrado);
            if (await CentroPropio.TitularAsync(empresasContext, actual, ct) is not { EstaEliminada: false })
                return Result.Fallo(CentroPropio.EmpresaDadaDeBaja);
            if (await CentroPropio.NombreOcupadoAsync(centroRepositorio, actual, actual.Nombre, ct))
                return Result.Fallo(CentroPropio.NombreDuplicado);
            return await RestaurarAsync(actual, ct);
        }, cancellationToken);
    }

    private async Task<Centro?> ObtenerRestaurableAsync(Guid id, CancellationToken cancellationToken)
    {
        // Releído aunque el contexto (uno por circuito en Blazor Server) ya lo rastreara: si no, se decidiría con lo que
        // había antes de esperar el candado. Por la misma razón se descarta el alcance memoizado antes de comprobar la
        // Asignación de Cartera (la autorización de escritura pudo memoizarlo antes de la espera), igual que en
        // BloqueoRespuestaSugerida.ComprobarEnvioPorBuzonAsync. Revisión Codex de la PR #2104, ronda 2.
        invalidadorAlcance.Invalidar();
        var centro = await centroRepositorio.ObtenerIncluidoEliminadoActualizadoAsync(
            id, tenantActual.TenantId, cancellationToken);

        if (centro is null || !centro.EstaEliminado)
            return null;

        // Como en la baja, el ámbito efectivo del Tenant entero cubre los Centros de Trabajo del Tenant propietario,
        // también si su Empresa titular carece de la marca de Cliente empresarial. Para un ámbito acotado se comprueba
        // la Empresa titular persistida, porque la lista de Centros excluye los dados de baja.
        if (AmbitoComunicacionesSoloInbound.Activo
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken)
            || (!await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken)
                && !await alcanceDatos.ClienteVisibleAsync(centro.ClienteId, cancellationToken)))
            return null;

        return centro;
    }

    private async Task<Result> RestaurarAsync(Centro centro, CancellationToken cancellationToken)
    {
        centro.Restaurar();
        // Dos guardados en la misma transacción del candado: la regla A-1 lee el Centro, su Empresa y su modalidad de
        // gestión CAE de la base, donde el filtro de borrado lógico lo oculta hasta que la restauración se guarda.
        await unitOfWork.SaveChangesAsync(cancellationToken);

        // Solo Documentos de Empresa: la baja cerró las Asignaciones del Centro y la restauración no las reabre, así
        // que no hay Trabajadores con actividad en él; los Documentos de Trabajador no cambian.
        var accesosPlataforma = await centrosContext.CanalesGestionDocumental
            .Where(c => c.CentroId == centro.Id && c.Tipo == TipoCanalGestion.Plataforma)
            .ToListAsync(cancellationToken);
        if (accesosPlataforma.Count > 0
            && await altaAcreditaciones.AgregarPendientesAsync(
                new AltasConAcreditacion { Canales = accesosPlataforma, SoloDocumentosDeEmpresa = true }, cancellationToken) > 0)
            await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
