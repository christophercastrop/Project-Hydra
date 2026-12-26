using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontrataPorId;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Vehiculos.Queries.ObtenerVehiculoPorId;

[AreaDelEncargo("Vehiculos")]
public record ObtenerVehiculoPorIdQuery(Guid Id) : IRequest<VehiculoDetalleDto?>;

/// <summary>
/// <paramref name="DocumentosAlDia"/> cuenta los documentos <b>registrados</b> del Vehículo, no los exigidos:
/// todavía no existe un universo de documentos exigidos a un vehículo, así que «requeridos» es aquí «los que
/// tiene». Qué cuenta como al día lo decide <see cref="CumplimientoDocumental.EsConforme(EstadoDocumento)"/>,
/// igual que en el resto de porcentajes. <paramref name="PeorEstadoDocumental"/> es null sin documentos.
/// </summary>
/// <param name="Notas">
/// La «Nota interna» de la ficha 360 (<c>Vehiculo.Notas</c>). Solo viaja para los roles de
/// <see cref="PoliticaNotaInterna.RolesQueVenLaNotaInterna"/>; para cualquier otro es <c>null</c>.
/// </param>
/// <param name="NotaInternaVisible">
/// Si quien pregunta está entre esos roles y por tanto la ficha debe pintar la tarjeta «Nota interna» (aunque esté
/// vacía). Con <c>false</c> la ficha no la pinta: <c>Notas</c> nulo no distingue «sin nota» de «no te la enseño».
/// </param>
public record VehiculoDetalleDto(
    Guid Id,
    Guid? EmpresaId,
    Guid? SubcontrataId,
    string EmpleadorNombre,
    string Nombre,
    string Modelo,
    string NumeroPlaca,
    Guid Version,
    FraccionCumplimiento DocumentosAlDia,
    EstadoDocumento? PeorEstadoDocumental,
    string? Notas,
    bool NotaInternaVisible)
{
    public string? Tipo { get; init; }
    public string? Titularidad { get; init; }
    public string? RevisionGrua { get; init; }
    public string? DeclaracionCe { get; init; }
    public string? Aseguradora { get; init; }
    public string? Poliza { get; init; }
    public string? Recibo { get; init; }
    public IReadOnlyList<ConductorVehiculoDto> Conductores { get; init; } = [];

    /// <summary>La Empresa del Vehículo está eliminada: la ficha la nombra así y no enlaza con ella.</summary>
    public bool EmpleadorEliminado { get; init; }
}

public record ConductorVehiculoDto(Guid TrabajadorId, string NombreCompleto);

/// <summary>
/// <para>
/// <b>Nota interna: el corte es de aquí, no de la página.</b> La página Vehículo 360 solo admite a los roles del
/// equipo, pero esta consulta la envían también el panel del Vehículo y cualquier llamador futuro, y
/// <c>VehiculoVisibleAsync</c> responde por alcance, no por rol. El handler solo entrega la nota a los roles de
/// <see cref="PoliticaNotaInterna.RolesQueVenLaNotaInterna"/> —la misma lista blanca que Subcontrata
/// 360, una sola definición de quién ve una «Nota interna»—; a cualquier otro —Cliente, sin rol, uno futuro— le
/// responde <c>Notas = null</c> y <c>NotaInternaVisible = false</c>.
/// </para>
/// </summary>
public class ObtenerVehiculoPorIdQueryHandler(
    IEmpresasQueryContext empresasContext, IVehiculosQueryContext vehiculosContext, IAlcanceDatosService alcanceDatos,
    ICalculoEstadoDocumentalService calculoEstadoDocumental, IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerVehiculoPorIdQuery, VehiculoDetalleDto?>
{
    public async Task<VehiculoDetalleDto?> Handle(ObtenerVehiculoPorIdQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.VehiculoVisibleAsync(request.Id, cancellationToken)) return null;

        var visibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);

        var vehiculo = await vehiculosContext.Vehiculos
            .Where(v => v.Id == request.Id)
            .Select(v => new
            {
                v.Id,
                v.EmpresaId,
                v.SubcontrataId,
                v.Nombre,
                v.Modelo,
                v.NumeroPlaca,
                v.Version,
                v.Notas,
                v.Tipo,
                v.Titularidad,
                v.RevisionGrua,
                v.DeclaracionCe,
                v.Aseguradora,
                v.Poliza,
                v.Recibo,
                Conductores = v.Conductores
                    .Where(c => c.Trabajador.TenantId == v.TenantId && !c.Trabajador.EstaEliminado
                        && (visibles == null || visibles.Contains(c.TrabajadorId)))
                    .OrderBy(c => c.Trabajador.Apellidos).ThenBy(c => c.Trabajador.Nombre).ThenBy(c => c.TrabajadorId)
                    .Select(c => new ConductorVehiculoDto(c.TrabajadorId, c.Trabajador.Nombre + " " + c.Trabajador.Apellidos)).ToList()
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (vehiculo is null) return null;

        // Una Empresa con Vehículos ya no se puede dar de baja, pero hay bajas anteriores a esa regla: la ficha sigue abriendo.
        var empleadorId = vehiculo.EmpresaId ?? vehiculo.SubcontrataId;
        var empleadorNombre = await empresasContext.Empresas
            .Where(e => e.Id == empleadorId).Select(e => e.RazonSocial).FirstOrDefaultAsync(cancellationToken);

        var estados = await calculoEstadoDocumental.CalcularEstadosDeDocumentosDeVehiculoAsync(vehiculo.Id, cancellationToken);
        EstadoDocumento? peorEstado = estados.Count == 0 ? null : estados.MinBy(SeveridadEstadoDocumento.Rango);

        var veLaNota = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);

        return new VehiculoDetalleDto(
            vehiculo.Id, vehiculo.EmpresaId, vehiculo.SubcontrataId, empleadorNombre ?? "Empresa eliminada", vehiculo.Nombre, vehiculo.Modelo,
            vehiculo.NumeroPlaca, vehiculo.Version, CumplimientoDocumental.Evaluar(estados), peorEstado,
            Notas: veLaNota ? vehiculo.Notas : null, NotaInternaVisible: veLaNota)
        {
            EmpleadorEliminado = empleadorNombre is null,
            Tipo = vehiculo.Tipo,
            Titularidad = vehiculo.Titularidad,
            RevisionGrua = vehiculo.RevisionGrua,
            DeclaracionCe = vehiculo.DeclaracionCe,
            Aseguradora = vehiculo.Aseguradora,
            Poliza = vehiculo.Poliza,
            Recibo = vehiculo.Recibo,
            Conductores = vehiculo.Conductores
        };
    }
}

internal sealed class VisibilidadHistorialVehiculo(IVehiculosQueryContext vehiculosContext, IAlcanceDatosService alcanceDatos)
    : IVisibilidadFichaDeAuditoria
{
    public string EntidadTipo => "Vehiculo";

    public async Task<bool> EsVisibleAsync(Guid entidadId, CancellationToken cancellationToken) =>
        await alcanceDatos.VehiculoVisibleAsync(entidadId, cancellationToken)
        && await vehiculosContext.Vehiculos.AnyAsync(v => v.Id == entidadId, cancellationToken);
}
