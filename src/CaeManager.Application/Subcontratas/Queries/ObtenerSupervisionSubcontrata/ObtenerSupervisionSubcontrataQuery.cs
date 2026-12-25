using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Centros;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Proyectos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Subcontratas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Subcontratas.Queries.ObtenerSupervisionSubcontrata;

/// <summary>
/// La vista de supervisión de ADR-005 § 2.3: para cada Centro relevante de la
/// Subcontrata, los tipos documentales que ese Centro exige
/// (<c>TipoDocumentoCentro</c> vía <see cref="ResolucionTipoDocumentoCentro"/> —
/// no existe un segundo catálogo de requisitos) con la última verificación
/// externa no eliminada y el estado derivado
/// (<see cref="CalculadoraEstadoSupervision"/>, nunca almacenado).
///
/// Centros relevantes = donde tiene actividad real (trabajadores con
/// asignación activa) ∪ donde ya hay verificaciones registradas. Para la
/// primera verificación de un centro sin nada, <c>CentrosSeleccionables</c>
/// ofrece los centros de los Clientes vinculados a la subcontrata — sin
/// relación directa Subcontrata–Centro en el modelo (decisión explícita,
/// ADR-005 § 2.4).
///
/// Las dos listas se acotan a los Centros visibles para quien pregunta
/// (<see cref="IAlcanceDatosService.ObtenerCentroIdsVisiblesAsync"/>): que la
/// Subcontrata sea visible no hace visibles todos los Centros donde trabaja o
/// tiene verificaciones. Un Centro no visible no aporta fila, razón social ni
/// verificación, y los recuentos que el panel deriva de este DTO (Centros,
/// requisitos sin verificar, última verificación) cuentan solo lo visible.
/// No es el mismo corte que el cumplimiento de la Subcontrata
/// (<c>CalculoEstadoSubcontrataService</c>), que se acota por Trabajadores
/// visibles y cuenta todos los Centros de cada uno de ellos.
/// </summary>
[AreaDelEncargo("Subcontratas")]
public record ObtenerSupervisionSubcontrataQuery(Guid SubcontrataId) : IRequest<SupervisionSubcontrataDto?>;

public record SupervisionSubcontrataDto(
    IReadOnlyList<SupervisionCentroDto> Centros,
    IReadOnlyList<CentroSeleccionableDto> CentrosSeleccionables);

public record SupervisionCentroDto(
    Guid CentroId, string CentroNombre, string ClienteRazonSocial, IReadOnlyList<SupervisionTipoDto> Tipos,
    bool FaltaVinculoConElCliente = false);

public record SupervisionTipoDto(
    Guid TipoDocumentoId,
    string TipoDocumentoNombre,
    bool Exigido,
    EstadoSupervision Estado,
    UltimaVerificacionDto? UltimaVerificacion);

public record UltimaVerificacionDto(
    Guid Id,
    DateOnly FechaVerificacion,
    ResultadoVerificacionExterna Resultado,
    DateOnly? ValidoHasta,
    string? Observaciones,
    bool TieneEvidencia,
    string? EvidenciaNombreArchivo, Guid Version = default);

public record CentroSeleccionableDto(Guid CentroId, string CentroNombre, string ClienteRazonSocial);

public class ObtenerSupervisionSubcontrataQueryHandler(
    ISubcontratasQueryContext subcontratasContext,
    IAsignacionesQueryContext asignacionesContext,
    ITrabajadoresQueryContext trabajadoresContext,
    ICentrosQueryContext centrosContext,
    IEmpresasQueryContext empresasContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IConfiguracionQueryContext configuracionContext,
    IAlcanceDatosService alcanceDatos,
    IProyectosQueryContext proyectosContext)
    : IRequestHandler<ObtenerSupervisionSubcontrataQuery, SupervisionSubcontrataDto?>
{
    public async Task<SupervisionSubcontrataDto?> Handle(
        ObtenerSupervisionSubcontrataQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.SubcontrataVisibleAsync(request.SubcontrataId, cancellationToken))
            return null;

        // Toda lectura de Centros de esta consulta pasa por aquí: ni la
        // actividad, ni una verificación ya registrada, ni una Relación
        // Empresarial vigente hacen visible un Centro que quien pregunta no ve.
        var centrosVisibles = centrosContext.Centros;
        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (centroIdsVisibles is not null)
            centrosVisibles = centrosVisibles.Where(c => centroIdsVisibles.Contains(c.Id));

        // Centros de los Clientes vinculados — candidatos para registrar la
        // primera verificación de un centro sin historial ni actividad.
        //
        // F4.2b: repuntado de SubcontratasClientes a RelacionEmpresarial. El
        // filtro de vigencia es el cambio de comportamiento real: legacy
        // borraba la fila al desvincular, así que "esta subcontrata dejó de
        // trabajar con ese cliente" no era un estado representable; ahora sí
        // lo es, y sin filtrar seguiríamos ofreciendo los centros de un
        // cliente ya desvinculado como candidatos a primera verificación.
        //
        // El discriminador EsCritico != null hace explícita una garantía que
        // hoy presta el JOIN a Centros (Centro.ClienteId siempre referencia
        // una fila ex-Cliente): al declararlo aquí, deja de depender de una
        // tabla ajena — que además es justo la que F5 va a reescribir. De
        // paso ahorra el tercer JOIN, porque centro.ClienteId == clienteReal.Id
        // por construcción.
        var centrosDeClientesVinculados = await (
            from r in empresasContext.RelacionesEmpresariales
            where r.ProveedoraId == request.SubcontrataId && r.VigenciaHasta == null
            join clienteReal in empresasContext.Empresas.Where(e => e.EsCritico != null)
                on r.ClienteId equals clienteReal.Id
            join centro in centrosVisibles on clienteReal.Id equals centro.ClienteId
            select new { centro.Id, centro.Nombre, clienteReal.RazonSocial, centro.GestionCae })
            .Distinct()
            .ToListAsync(cancellationToken);

        // P1-X2: un Centro sin gestión CAE no acredita nada: no se ofrece para verificar.
        var centrosSeleccionables = centrosDeClientesVinculados
            .Where(c => c.GestionCae != ModalidadGestionCae.SinGestionCae)
            .Select(c => new CentroSeleccionableDto(c.Id, c.Nombre, c.RazonSocial))
            .ToList();

        // Un Centro de la supervisión fuera de este conjunto está ahí por su actividad o su historial, pero sin la
        // relación con su Cliente no admite verificaciones nuevas: la ficha lo dice en vez de ofrecer registrarla.
        var centrosVinculados = centrosDeClientesVinculados.Select(c => c.Id).ToHashSet();

        // Personal activo de la Subcontrata por Centro, con su tipo de contratación: decide la serie documental
        // (decisión 2026-10-16) de los tipos de Ámbito Trabajador en el checklist de cada Centro.
        var personalPorCentro = await (
            from asignacion in asignacionesContext.Asignaciones
            where asignacion.FechaBaja == null
            join trabajador in trabajadoresContext.Trabajadores on asignacion.TrabajadorId equals trabajador.Id
            where trabajador.SubcontrataId == request.SubcontrataId
            select new { asignacion.CentroId, trabajador.Id, trabajador.TipoContratacion })
            .Distinct()
            .ToListAsync(cancellationToken);

        // Un voluntario sin evento vigente ni futuro está inactivo (mismo criterio que CalculoEstadoSubcontrataService):
        // el Centro sigue en la supervisión por su asignación, pero no cuenta como personal para decidir la serie.
        var voluntariosInactivos = (await ActividadVoluntarios
                .VoluntariosInactivosIds(
                    trabajadoresContext.Trabajadores.Where(t => t.SubcontrataId == request.SubcontrataId),
                    proyectosContext, DiaDeNegocio.Hoy())
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var centroIdsConActividad = personalPorCentro.Select(p => p.CentroId).Distinct().ToList();
        var tiposContratacionPorCentro = personalPorCentro
            .Where(p => !voluntariosInactivos.Contains(p.Id))
            .GroupBy(p => p.CentroId)
            .ToDictionary(g => g.Key, g => g.Select(p => p.TipoContratacion).Distinct().ToList());

        var verificaciones = await subcontratasContext.VerificacionesExternaSubcontrata
            .Where(v => v.SubcontrataId == request.SubcontrataId)
            .Select(v => new
            {
                v.Id,
                v.Version,
                v.CentroId,
                v.TipoDocumentoId,
                v.FechaVerificacion,
                v.Resultado,
                v.ValidoHasta,
                v.Observaciones,
                v.EvidenciaArchivoRuta,
                v.EvidenciaNombreArchivo,
                v.CreadoEnUtc
            })
            .ToListAsync(cancellationToken);

        var centroIds = centroIdsConActividad
            .Union(verificaciones.Select(v => v.CentroId))
            .ToList();

        if (centroIds.Count == 0)
            return new SupervisionSubcontrataDto([], OrdenarSeleccionables(centrosSeleccionables));

        var centros = await (
            from centro in centrosVisibles
            where centroIds.Contains(centro.Id)
            join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
            select new
            {
                centro.Id,
                centro.Nombre,
                ClienteRazonSocial = cliente.RazonSocial,
                centro.GestionCae,
                // Un Centro propio tiene como titular a la Empresa propia: no hay Cliente empresarial que vincular.
                TitularEsClienteEmpresarial = !cliente.EsPropia
            })
            .ToListAsync(cancellationToken);

        // El portal del titular exige documentación de la empresa subcontratista
        // y de su personal — los ámbitos Cliente/Vehiculo/Proyecto no describen
        // exigencias a una subcontrata.
        var tiposCandidatos = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador || t.AmbitoAplicacion == AmbitoAplicacion.Empresa)
            .Select(t => new
            {
                t.Id,
                t.Nombre,
                CuentaParaCumplimiento = t.Requerido == RequisitoDocumental.Si,
                t.Orden,
                t.AmbitoAplicacion,
                t.TiposContratacionDeSerie
            })
            .OrderBy(t => t.Orden)
            .ToListAsync(cancellationToken);

        var tipoIdsCandidatos = tiposCandidatos.Select(t => t.Id).ToHashSet();

        var filasPorPar = (await tiposDocumentoContext.TiposDocumentoCentros.AsNoTracking()
            .Where(tc => tipoIdsCandidatos.Contains(tc.TipoDocumentoId) && centroIds.Contains(tc.CentroId))
            .ToListAsync(cancellationToken))
            .ToDictionary(tc => (tc.TipoDocumentoId, tc.CentroId));

        var parametros = await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken);
        var hoy = DiaDeNegocio.Hoy();

        var ultimaPorPar = verificaciones
            .GroupBy(v => (v.CentroId, v.TipoDocumentoId))
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(v => v.FechaVerificacion).ThenByDescending(v => v.CreadoEnUtc).First());

        var nombreTipoPorId = tiposCandidatos.ToDictionary(t => t.Id, t => t.Nombre);

        var resultado = new List<SupervisionCentroDto>();

        foreach (var centro in centros.OrderBy(c => c.ClienteRazonSocial).ThenBy(c => c.Nombre))
        {
            var tipos = new List<SupervisionTipoDto>();

            foreach (var tipo in tiposCandidatos)
            {
                // P1-X2: sin gestión CAE nada es exigido; las verificaciones ya
                // registradas se siguen mostrando (se conserva todo).
                // Serie documental por tipo de contratación: un tipo de Ámbito Trabajador se exige de serie en el
                // Centro si algún Trabajador activo de la Subcontrata allí tiene un tipo de contratación de su
                // serie; la fila explícita del Centro manda igual que siempre. Sin personal en el Centro (solo
                // verificaciones registradas), regla general sin serie: no hay a quién aplicarla.
                var exigido = centro.GestionCae != ModalidadGestionCae.SinGestionCae
                    && (tipo.AmbitoAplicacion == AmbitoAplicacion.Trabajador
                        && tiposContratacionPorCentro.TryGetValue(centro.Id, out var tiposContratacionDelPersonal)
                            ? tiposContratacionDelPersonal.Any(tipoContratacion => ResolucionTipoDocumentoCentro.Aplica(
                                filasPorPar, tipo.Id, centro.Id, tipo.CuentaParaCumplimiento,
                                tipo.TiposContratacionDeSerie, tipoContratacion))
                            : ResolucionTipoDocumentoCentro.Aplica(filasPorPar, tipo.Id, centro.Id, tipo.CuentaParaCumplimiento));
                var tieneVerificacion = ultimaPorPar.TryGetValue((centro.Id, tipo.Id), out var ultima);

                // Un tipo no exigido sin verificaciones no es una fila: el
                // checklist son las exigencias del Centro más los hechos ya
                // registrados (aunque el requisito se haya excluido después).
                if (!exigido && !tieneVerificacion)
                    continue;

                var estado = CalculadoraEstadoSupervision.Calcular(
                    tieneVerificacion ? ultima!.Resultado : null,
                    tieneVerificacion ? ultima!.ValidoHasta : null,
                    hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias);

                tipos.Add(new SupervisionTipoDto(
                    tipo.Id, tipo.Nombre, exigido, estado,
                    tieneVerificacion
                        ? new UltimaVerificacionDto(
                            ultima!.Id, ultima.FechaVerificacion, ultima.Resultado, ultima.ValidoHasta,
                            ultima.Observaciones, ultima.EvidenciaArchivoRuta is not null, ultima.EvidenciaNombreArchivo, ultima.Version)
                        : null));
            }

            // Verificaciones de tipos que ya no están en el catálogo candidato
            // (p. ej. tipo cambiado de ámbito) no se muestran — el hecho sigue
            // en la base de datos, la vista se limita al checklist vivo.
            resultado.Add(new SupervisionCentroDto(centro.Id, centro.Nombre, centro.ClienteRazonSocial, tipos,
                // Sin gestión CAE no se verifica ni con el vínculo: pedirlo no llevaría a nada.
                FaltaVinculoConElCliente: centro.TitularEsClienteEmpresarial
                    && centro.GestionCae != ModalidadGestionCae.SinGestionCae
                    && !centrosVinculados.Contains(centro.Id)));
        }

        return new SupervisionSubcontrataDto(resultado, OrdenarSeleccionables(centrosSeleccionables));
    }

    private static List<CentroSeleccionableDto> OrdenarSeleccionables(List<CentroSeleccionableDto> centros) =>
        centros.OrderBy(c => c.ClienteRazonSocial).ThenBy(c => c.CentroNombre).ToList();
}
