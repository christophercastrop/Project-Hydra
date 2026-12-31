using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries;

public sealed record ActividadContratoDto(
    Guid Id, Guid ActividadId, DateOnly PrimerDia, DateOnly? UltimoDia, bool Anulada, Guid Version);

/// <param name="Notas">Nulas si la política de «Nota interna» impide leerlas, aunque tengan contenido.</param>
/// <param name="VigenteHoy">El criterio de <c>ContratoAcceso.VigenteEn</c> evaluado en el día de negocio de hoy.</param>
/// <param name="Estado">El estado del ciclo de vida (B-05): <c>ContratoAcceso.EstadoEfectivo</c>, que da Finalizado al contrato que cerró la versión anterior durante el relevo y al Suspendido finalizado (que conserva la columna en Suspendido para no dar acceso).</param>
/// <param name="CupoTrabajadores">Null = sin límite; igual en <paramref name="CupoSubcontratas"/>.</param>
/// <param name="Vinculado">Si el contrato ya está vinculado con el Tenant TEC (DN-1): solo el sí o el no, nunca el identificador del Tenant TEC.</param>
/// <param name="EmpresaContratistaId">La de la primera participación (columna de compatibilidad de IN-44): no cambia aunque se
/// retire. Las Empresas contratistas del contrato están en <paramref name="Participaciones"/>.</param>
public record ContratoAccesoDto(
    Guid Id,
    Guid ClienteEmpresarialId,
    Guid CentroId,
    Guid EmpresaContratistaId,
    DateOnly FechaInicio,
    DateOnly? FechaFin,
    DateOnly? FechaCierreReal,
    bool EstaAbierto,
    bool VigenteHoy,
    string? Notas,
    Guid Version,
    EstadoContratoAcceso Estado,
    TipoContratoAcceso? Tipo,
    PropiaActividadContrato? PropiaActividad,
    int? NivelMaxSubcontrata,
    int? CupoTrabajadores,
    int? CupoSubcontratas,
    string? MotivoCupo,
    IReadOnlyList<ParticipacionContratoAccesoDto> Participaciones,
    bool Vinculado = false)
{
    /// <summary>
    /// Plantillas consultadas que alcanzan al contrato. Nulo si no se ha consultado su uso o si quien consulta no opera desde el
    /// lado de gestión («sin dato», no cero). Un listado sin contratos no lleva esta señal: sin contratos visibles el uso es cero,
    /// y el listado de plantillas aplica las mismas puertas (LeerInbound y lado de gestión) antes de llegar aquí.
    /// </summary>
    public IReadOnlyList<Guid>? PlantillaIds { get; init; }

    /// <summary>Solo en la vista previa de retirada. Sin dato y cero afectados son resultados distintos.</summary>
    public EfectoRetiradaParticipacionDto? EfectoRetirada { get; init; }

    /// <summary>Solo en la página del listado. Sin cifra autorizada o disponible no se muestra el aviso.</summary>
    public int? AsignacionesPorDecidir { get; init; }

    /// <summary>Nombre propio del contrato, o nulo si no tiene.</summary>
    public string? Nombre { get; init; }

    /// <summary>El contrato general del Centro al que pertenece esta fila, una por Empresa contratista; nulo en un contrato propio.</summary>
    public Guid? ContratoGeneralId { get; init; }
    public DateOnly? InicioGeneralSiAcotado { get; init; }
    public DateOnly? FinGeneralSiAcotado { get; init; }
    public DateOnly InicioComun => InicioGeneralSiAcotado ?? FechaInicio;
    public DateOnly? FinComun => InicioGeneralSiAcotado is null ? FechaFin : FinGeneralSiAcotado;

    /// <summary>Máximo de Trabajadores de cada subcontratista. Null = sin límite.</summary>
    public int? CupoTrabajadoresSubcontratista { get; init; }

    /// <summary>Depende solo de la política de lectura, incluso cuando las notas están vacías.</summary>
    public bool NotasVisibles { get; init; }

    /// <summary>Fin contratado anterior al día de negocio, sin cierre real y todavía renovable por estado.</summary>
    public bool VencidoSinCierre { get; init; }

    /// <summary>En el índice del listado, la lista vacía indica que no se consultaron las participaciones.</summary>
    public bool ParticipacionesCargadas { get; init; } = true;

    /// <summary>Solo la ficha pide las Actividades. Nulo indica que no se consultaron.</summary>
    public IReadOnlyList<ActividadContratoDto>? Actividades { get; init; }

    /// <summary>Salvo para el índice, el contrato debe traer las participaciones cargadas mediante Include.</summary>
    public static ContratoAccesoDto Desde(ContratoAcceso c, DateOnly hoy, bool conNotaInterna, bool incluirParticipaciones = true) =>
        new(c.Id, c.ClienteEmpresarialId, c.CentroId, c.EmpresaContratistaId, c.FechaInicio, c.FechaFin, c.FechaCierreReal,
            c.EstaAbierto, c.VigenteEn(hoy), conNotaInterna ? c.Notas : null, c.Version,
            c.EstadoEfectivo, c.Tipo, c.PropiaActividad, c.NivelMaxSubcontrata, c.CupoTrabajadores, c.CupoSubcontratas, c.MotivoCupo,
            incluirParticipaciones ? ProyectarParticipaciones(c) : [],
            c.TenantContratistaId is not null)
        {
            Nombre = c.Nombre,
            ContratoGeneralId = c.ContratoGeneralId,
            InicioGeneralSiAcotado = c.InicioGeneralSiAcotado,
            FinGeneralSiAcotado = c.FinGeneralSiAcotado,
            CupoTrabajadoresSubcontratista = c.CupoTrabajadoresSubcontratista,
            NotasVisibles = conNotaInterna,
            ParticipacionesCargadas = incluirParticipaciones,
            VencidoSinCierre = c.FechaFin < hoy && c.FechaCierreReal is null
                && c.Estado is EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido
        };

    private static IReadOnlyList<ParticipacionContratoAccesoDto> ProyectarParticipaciones(ContratoAcceso contrato)
    {
        var porId = contrato.Participaciones.ToDictionary(p => p.Id);
        var resultado = new List<ParticipacionContratoAccesoDto>(porId.Count);
        foreach (var p in porId.Values.OrderBy(p => p.FechaAlta).ThenBy(p => p.FechaRetirada ?? DateOnly.MaxValue).ThenBy(p => p.Id))
        {
            var nivel = 0;
            var actual = p;
            while (actual.ParticipacionPadreId is { } padre)
            {
                if (++nivel > CondicionesContratoAcceso.NivelSubcontrataMaximo || !porId.TryGetValue(padre, out actual))
                    throw new InvalidOperationException("La cadena de Participaciones del contrato está incompleta o es inválida.");
            }
            resultado.Add(new(p.Id, p.EmpresaContratistaId, p.Estado, p.FechaAlta, p.FechaRetirada)
            {
                ParticipacionPadreId = p.ParticipacionPadreId,
                NivelSubcontratacion = nivel,
            });
        }
        return resultado;
    }
}

/// <summary>
/// La participación de una Empresa contratista en un contrato de acceso (IN-44), en el orden de alta (a igual alta, la que termina antes). Incluye las retiradas y
/// las anuladas, que son su historial; la presencia la da <paramref name="Estado"/>, no la ausencia de
/// <paramref name="FechaRetirada"/>.
/// </summary>
/// <param name="FechaRetirada">El día de la retirada: la Empresa contratista deja de contar ese mismo día; solo en una Retirada.</param>
public record ParticipacionContratoAccesoDto(
    Guid Id,
    Guid EmpresaContratistaId,
    EstadoParticipacionContrato Estado,
    DateOnly FechaAlta,
    DateOnly? FechaRetirada)
{
    public Guid? ParticipacionPadreId { get; init; }
    public int NivelSubcontratacion { get; init; }
}
