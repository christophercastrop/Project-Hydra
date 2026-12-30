using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;

/// <summary>
/// Alimenta "Detalle de la visita": a diferencia de PestanaDocumentacion
/// (que lista TODOS los Documentos de una Empresa/Trabajador, sin importar
/// si tienen algo que ver con este Centro), aquí solo se muestra lo que
/// aplica al Centro de la visita — un Trabajador puede tener un Documento
/// vencido de un TipoDocumento que este Centro excluye explícitamente
/// (<c>TipoDocumentoCentro.Incluido = false</c>, Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.4),
/// y eso no debe interferir en esta vista.
///
/// La Comprobación previa y el desplegable de preparación muestran a todos los Trabajadores vinculados a la Visita y
/// su documentación aplicable si el Centro es visible (<see cref="AlcanceDatosServiceExtensions.CentroVisibleAsync"/>),
/// aunque queden fuera del Ámbito de Cartera del Gestor CAE. Esta vía de remedio evita indicar «sin pendientes» si hay
/// personas sin acreditar que van a entrar (decisión de producto del 2026-12-07 por prevención de riesgos laborales).
///
/// Incluye "Faltante" (documento obligatorio sin ningún Documento) tanto
/// para Empresa como para Trabajador — a diferencia de ObtenerAlertasQuery/
/// CalculoEstadoCentroService, que solo lo calculan para Trabajador; aquí sí
/// se extiende a Empresa a petición explícita del usuario para esta vista.
///
/// Un Documento en renuncia no cubre el requisito: si el Tipo es exigido y nada más lo cubre, se lista el Documento
/// (con su id y archivo) en estado «Faltante».
///
/// Cada sección viene pre-ordenada por severidad (Faltante, Vencido,
/// Urgente, Próximo, Vigente) y sin SinCaducidad — es el orden en el que el
/// Gestor CAE quiere verlos, y el peor estado de la sección es el primer
/// elemento tras ordenar.
/// </summary>
[AreaDelEncargo("Visitas")]
public record ObtenerDocumentacionVisitaQuery(Guid VisitaId) : IRequest<DocumentacionVisitaDto?>;

/// <param name="Cobertura">
/// Si el Tipo queda cubierto hasta el último día de la Visita con las condiciones de este Centro. Es del Tipo, no del
/// Documento: todos los del mismo Tipo y propietario llevan la misma. <c>Estado</c> y <c>FechaVencimiento</c> siguen
/// siendo los generales del Documento a día de hoy, y pueden no coincidir.
/// </param>
/// <param name="VencimientoEnElCentro">
/// Solo con <see cref="CoberturaDeVisita.VenceAntes"/>: el último vencimiento efectivo en este Centro entre los Documentos
/// del Tipo, que es el que no llega. Null con cualquier otra cobertura.
/// </param>
public record DocumentoVisitaItemDto(
    Guid? DocumentoId, Guid? TrabajadorId, Guid TipoDocumentoId, string TipoDocumentoNombre,
    EstadoDocumento Estado, DateOnly? FechaVencimiento, string? ArchivoUrl,
    CoberturaDeVisita Cobertura = CoberturaDeVisita.SinConfirmar, DateOnly? VencimientoEnElCentro = null);

/// <summary>Con el vencimiento de <see cref="ReglaBloqueoDeAcceso.VencimientoEfectivo"/>, el mismo del plan de alta de la Visita.</summary>
public enum CoberturaDeVisita
{
    /// <summary>No se sabe cuándo vence, y el Centro no impone periodicidad.</summary>
    SinConfirmar,
    /// <summary>Cubre hasta el último día, o el Tipo no se exige: el plan de alta tampoco pide nada por él.</summary>
    Cubierto,
    /// <summary>Ya venció para este Centro, o vence antes de que acabe la Visita.</summary>
    VenceAntes,
    Falta
}

public record SeccionDocumentacionDto(EstadoDocumento PeorEstado, IReadOnlyList<DocumentoVisitaItemDto> Documentos)
{
    public IReadOnlyList<string> TiposSinArchivo { get; init; } = [];
}

public record TrabajadorDocumentacionDto(
    Guid TrabajadorId, string NombreCompleto, string EmpleadorNombre, SeccionDocumentacionDto Documentacion);

/// <param name="RequiereGestionCae">
/// En un Centro sin gestión CAE no se exige nada: las secciones enseñan los Documentos que existan, y quien resuma no puede
/// leer en ellas ni «falta» ni «todo en orden».
/// </param>
/// <param name="TrabajadoresNoEncontrados">
/// Vinculados a la Visita que ya no se pueden leer (Trabajador eliminado): no están en <c>Trabajadores</c>, así que con
/// alguno no se puede afirmar que no falte nada.
/// </param>
public record DocumentacionVisitaDto(
    Guid EmpresaId, SeccionDocumentacionDto Empresa, IReadOnlyList<TrabajadorDocumentacionDto> Trabajadores,
    bool RequiereGestionCae = true, int TrabajadoresNoEncontrados = 0)
{
    public IEnumerable<string> SinArchivo => Empresa.TiposSinArchivo.Concat(Trabajadores.SelectMany(t =>
        t.Documentacion.TiposSinArchivo.Select(tipo => $"{tipo} - {t.NombreCompleto}")));
}

public class ObtenerDocumentacionVisitaQueryHandler(
    IVisitasQueryContext visitasContext,
    ICentrosQueryContext centrosContext,
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext,
    IConfiguracionQueryContext configuracionContext,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerDocumentacionVisitaQuery, DocumentacionVisitaDto?>
{
    public async Task<DocumentacionVisitaDto?> Handle(ObtenerDocumentacionVisitaQuery request, CancellationToken cancellationToken)
    {
        var visita = await visitasContext.Visitas
            .Where(v => v.Id == request.VisitaId)
            .Select(v => new { v.Id, v.CentroId, v.FechaFin })
            .FirstOrDefaultAsync(cancellationToken);

        if (visita is null) return null;
        if (!await alcanceDatos.CentroVisibleAsync(visita.CentroId, cancellationToken)) return null;

        var centro = await centrosContext.Centros
            .Where(c => c.Id == visita.CentroId)
            .Select(c => new { c.Id, c.EmpresaId, c.GestionCae })
            .FirstOrDefaultAsync(cancellationToken);

        if (centro is null) return null;

        // P1-X2: un Centro sin gestión CAE no exige nada — la vista puede
        // enseñar los Documentos que existan, pero nunca un «Faltante».
        var centroDeLaVisita = new CentroDeLaVisita(centro.Id, centro.EmpresaId, centro.GestionCae != Domain.Centros.ModalidadGestionCae.SinGestionCae);

        var trabajadorIds = await visitasContext.VisitasTrabajadores
            .Where(vt => vt.VisitaId == request.VisitaId)
            .Select(vt => vt.TrabajadorId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var parametros = await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken);
        var exigida = await DocumentacionExigidaEnVisita.CargarAsync(
            tiposDocumentoContext, documentosContext, [centro.Id], [centro.EmpresaId], trabajadorIds, DiaDeNegocio.Hoy(), parametros, cancellationToken);

        var trabajadores = await ConstruirTrabajadoresAsync(trabajadorIds, centroDeLaVisita, exigida, visita.FechaFin, cancellationToken);

        return new DocumentacionVisitaDto(
            centro.EmpresaId, exigida.DeEmpresa(centroDeLaVisita, visita.FechaFin), trabajadores, centroDeLaVisita.RequiereGestionCae,
            trabajadorIds.Count - trabajadores.Count);
    }

    private async Task<IReadOnlyList<TrabajadorDocumentacionDto>> ConstruirTrabajadoresAsync(
        IReadOnlyList<Guid> trabajadorIds, CentroDeLaVisita centro, DocumentacionExigidaEnVisita exigida, DateOnly fechaFin,
        CancellationToken cancellationToken)
    {
        if (trabajadorIds.Count == 0) return [];

        var trabajadores = await (
            from trabajador in trabajadoresContext.Trabajadores
            where trabajadorIds.Contains(trabajador.Id)
            join empresa in empresasContext.Empresas on trabajador.EmpresaId equals empresa.Id into empresasCoincidentes
            from empresa in empresasCoincidentes.DefaultIfEmpty()
            join subcontrata in empresasContext.Empresas on trabajador.SubcontrataId equals subcontrata.Id into subcontratasCoincidentes
            from subcontrata in subcontratasCoincidentes.DefaultIfEmpty()
            orderby trabajador.Apellidos, trabajador.Nombre
            select new
            {
                trabajador.Id,
                Nombre = trabajador.Nombre + " " + trabajador.Apellidos,
                trabajador.TipoContratacion,
                EmpleadorNombre = empresa != null ? empresa.RazonSocial : (subcontrata != null ? subcontrata.RazonSocial : "—")
            })
            .ToListAsync(cancellationToken);

        return trabajadores
            .Select(t => new TrabajadorDocumentacionDto(
                t.Id, t.Nombre, t.EmpleadorNombre, exigida.DeTrabajador(centro, t.Id, t.TipoContratacion, fechaFin)))
            .ToList();
    }
}
