using CaeManager.Application.Centros;
using CaeManager.Application.Plantillas;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.PaqueteDocumental;

/// <summary>
/// Un Documento generado desde una plantilla para un Centro puede llevar escritos los datos de ese Centro y de su Cliente empresarial,
/// pero el Documento es del Trabajador o de la Empresa y no lo dice: el Centro solo consta en <c>DocumentoGenerado.CentroId</c>. Esta es
/// la regla que decide si puede llegar a un Cliente empresarial: en el paquete de la Visita, el de la Empresa, la entrega de la extensión y lo que abre
/// su propio usuario (<see cref="Common.IAlcanceDatosService.ObtenerDocumentoIdsHechosParaOtroClienteAsync"/>).
/// <para>
/// Haberse generado con un Centro no basta: también hace falta para que salga la razón social de la Empresa, y una entrega de EPI
/// así vale para todos. Es de un Cliente empresarial si la plantilla está atada a uno (o a un Centro) o si alguno de sus campos puede llevar sus datos;
/// también si lleva los de una Empresa que no es la del Trabajador, porque la puso el Centro.
/// </para>
/// <para>
/// Lo que renueva a uno de esos Documentos sigue su suerte: lo normal es que sea el mismo papel, ya firmado. Se siguen las sustituciones que
/// hizo una persona, no la clasificación automática de datos existentes, que enlazó Documentos independientes.
/// </para>
/// <para>
/// No alcanza a lo que TALVEG no sabe: un PDF subido a mano sin renovar el generado, uno generado sin Centro con una plantilla sin atar o lo que ya
/// traiga impreso el formulario.
/// </para>
/// </summary>
public static class DocumentosHechosParaOtroCliente
{
    /// <summary>
    /// De <paramref name="documentoIds"/>, los hechos para un Cliente empresarial que no es <paramref name="clienteEmpresarialId"/>. Sin
    /// Cliente empresarial de destino, todos los hechos para uno concreto. Si el Centro para el que se hizo ya no se puede leer, no se sabe
    /// de quién era y cuenta como de otro. El Tenant propietario procede de la misma consulta local que acota el
    /// paquete o el canal. No se vuelve a deducir de un Documento que puede haber pasado a la papelera.
    /// </summary>
    public static async Task<ControlSalidaDocumento> FiltrarAsync(
        IPlantillasQueryContext plantillasContext, ICentrosQueryContext centrosContext, ITrabajadoresQueryContext trabajadoresContext,
        IDocumentosQueryContext documentosContext, Guid tenantPropietarioId, IEnumerable<Guid> documentoIds,
        Guid? clienteEmpresarialId, CancellationToken cancellationToken)
    {
        var ids = documentoIds.ToHashSet();
        if (ids.Count == 0) return new ControlSalidaDocumento(ids, new Dictionary<Guid, FirmaDeCopia?>());

        // Hacia atrás, incluidas las renovaciones cuyo original ya está en la papelera.
        var sustitutoDe = new Dictionary<Guid, Guid>();
        for (var nivel = ids.ToList(); nivel.Count > 0;)
        {
            var anteriores = await Sustituciones(documentosContext, tenantPropietarioId)
                .Where(d => nivel.Contains(d.SustituidoPorDocumentoId!.Value))
                .Select(d => new { d.Id, SustitutoId = d.SustituidoPorDocumentoId!.Value })
                .ToListAsync(cancellationToken);
            nivel = anteriores.Where(a => sustitutoDe.TryAdd(a.Id, a.SustitutoId)).Select(a => a.Id).ToList();
        }

        var conSuHistorial = ids.Concat(sustitutoDe.Keys).Distinct().ToList();
        var ajenos = await GeneradosParaOtroAsync(
            plantillasContext, centrosContext, trabajadoresContext, plantillasContext.DocumentosGenerados.Where(g => conSuHistorial.Contains(g.DocumentoId)),
            clienteEmpresarialId is { } destino ? [destino] : [], cancellationToken);

        foreach (var generado in ajenos.ToList())
        {
            for (var id = generado; sustitutoDe.TryGetValue(id, out var sustituto) && ajenos.Add(sustituto);)
                id = sustituto;
        }

        ajenos.IntersectWith(ids);
        var exigencias = await FirmaParaSalida.ExigenciasAsync(plantillasContext, tenantPropietarioId, conSuHistorial, cancellationToken);
        var firmas = await FirmaParaSalida.ComprobarAsync(documentosContext, tenantPropietarioId, exigencias, sustitutoDe, ids, cancellationToken);
        return new ControlSalidaDocumento(ajenos, firmas);
    }

    /// <summary>
    /// Todos los del Tenant hechos para un Cliente empresarial que no está en <paramref name="clienteEmpresarialIds"/>, con sus
    /// renovaciones, y los que aún no tienen ninguna de las firmas obligatorias. Son los que no puede leer el Usuario de Cliente.
    /// </summary>
    public static async Task<IReadOnlyCollection<Guid>> TodosLosAjenosAsync(
        IPlantillasQueryContext plantillasContext, ICentrosQueryContext centrosContext, ITrabajadoresQueryContext trabajadoresContext,
        IDocumentosQueryContext documentosContext, Guid tenantId, IReadOnlyCollection<Guid> clienteEmpresarialIds, CancellationToken cancellationToken)
    {
        var ajenos = await GeneradosParaOtroAsync(
            plantillasContext, centrosContext, trabajadoresContext, plantillasContext.DocumentosGenerados, clienteEmpresarialIds, cancellationToken);

        // Un solo recorrido hacia delante para destino y firma. Una renovación puede aportar su propia firma.
        var exigencias = await FirmaParaSalida.ExigenciasAsync(plantillasContext, tenantId, null, cancellationToken);
        var historial = new Dictionary<Guid, Guid>();
        for (var nivel = ajenos.Union(exigencias.Keys).ToList(); nivel.Count > 0;)
        {
            var siguientes = await Sustituciones(documentosContext, tenantId)
                .Where(d => nivel.Contains(d.Id))
                .Select(d => new { d.Id, Siguiente = d.SustituidoPorDocumentoId!.Value }).ToListAsync(cancellationToken);
            nivel = siguientes.Where(d => historial.TryAdd(d.Id, d.Siguiente)).Select(d => d.Siguiente).ToList();
        }

        foreach (var origen in ajenos.ToList())
        {
            for (var id = origen; historial.TryGetValue(id, out var siguiente) && ajenos.Add(siguiente);)
                id = siguiente;
        }

        var firmas = await FirmaParaSalida.ComprobarAsync(documentosContext, tenantId, exigencias, historial, null, cancellationToken);
        ajenos.UnionWith(firmas.Where(f => f.Value is null).Select(f => f.Key));
        return ajenos;
    }

    private static IQueryable<Documento> Sustituciones(IDocumentosQueryContext documentosContext, Guid tenantId) =>
        // Sin filtros, por los eliminados: quitar el generado no puede hacer general a su renovación. El Tenant va explícito.
        documentosContext.Documentos.IgnoreQueryFilters()
            // CK_Documentos_SustitucionCoherente garantiza el Id del sustituto cuando hay motivo.
            .Where(d => d.TenantId == tenantId
                && (d.MotivoSustitucion == MotivoSustitucionDocumento.Renovacion || d.MotivoSustitucion == MotivoSustitucionDocumento.SubidaNueva));

    /// <summary>Los generados que son de un Cliente empresarial que no está en <paramref name="destinos"/>, sin mirar sus renovaciones.</summary>
    private static async Task<HashSet<Guid>> GeneradosParaOtroAsync(
        IPlantillasQueryContext plantillasContext, ICentrosQueryContext centrosContext, ITrabajadoresQueryContext trabajadoresContext,
        IQueryable<DocumentoGenerado> candidatos, IReadOnlyCollection<Guid> destinos, CancellationToken cancellationToken)
    {
        var generados = await candidatos
            .Select(g => new { g.TenantId, g.DocumentoId, g.CentroId, g.TrabajadorId, g.EmpresaId, g.PlantillaDocumentoVersionId })
            .ToListAsync(cancellationToken);
        if (generados.Count == 0) return [];

        // Los campos de una versión confirmada, la única que genera, ya no cambian. Las de TALVEG no guardan sus campos aquí, así
        // que no se sabe qué llevan.
        var tenantId = generados[0].TenantId;
        var versionIds = generados.Select(g => g.PlantillaDocumentoVersionId).ToHashSet();
        var fuentesSinDatos = FuentesDePlantilla.FuentesSinDatosDelCliente;
        var fuentesDeLaEmpresa = FuentesDePlantilla.FuentesDeLaEmpresa;
        // La unión exterior conserva las versiones sin fuentes. Cada grupo solo recorre los campos de su versión.
        var campos = plantillasContext.PlantillasElemento.Where(e => e.TenantId == tenantId && e.FuenteDato != null);
        var versiones = await (
            from version in plantillasContext.PlantillasDocumentoVersion
            where version.TenantId == tenantId && versionIds.Contains(version.Id)
            join plantilla in plantillasContext.PlantillasDocumento.Where(p => p.TenantId == tenantId).CoordenadasDePlantillas()
                on version.PlantillaDocumentoId equals plantilla.Id
            join campo in campos on version.Id equals campo.PlantillaDocumentoVersionId into elementos
            from campo in elementos.DefaultIfEmpty()
            group campo by new { version.Id, plantilla.CentroId, plantilla.ClienteEmpresarialId, plantilla.Origen } into grupo
            select new
            {
                grupo.Key.Id,
                grupo.Key.CentroId,
                grupo.Key.ClienteEmpresarialId,
                NoSeSabeSiLlevaDatos = grupo.Key.Origen != OrigenPlantilla.Externa
                    || grupo.Count(e => e != null && !fuentesSinDatos.Contains(e.FuenteDato!.Value)) > 0,
                ConLaEmpresa = grupo.Count(e => e != null && fuentesDeLaEmpresa.Contains(e.FuenteDato!.Value)) > 0
            }).ToDictionaryAsync(v => v.Id, cancellationToken);

        var trabajadorIds = generados.Where(g => g.TrabajadorId != null).Select(g => g.TrabajadorId!.Value).Distinct().ToList();
        var empresaDelTrabajador = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIds.Contains(t.Id) && t.EmpresaId != null)
            .Select(t => new { t.Id, EmpresaId = t.EmpresaId!.Value })
            .ToDictionaryAsync(t => t.Id, t => t.EmpresaId, cancellationToken);

        // Se buscan los que valen para todos, no los que no: lo que no se pueda leer se aparta.
        generados.RemoveAll(g => versiones.TryGetValue(g.PlantillaDocumentoVersionId, out var version)
            && version.CentroId is null && version.ClienteEmpresarialId is null
            && (g.CentroId is null
                || (!version.NoSeSabeSiLlevaDatos
                    && (!version.ConLaEmpresa
                        || g.TrabajadorId is not { } trabajador // De la propia Empresa: lleva sus datos.
                        || (empresaDelTrabajador.TryGetValue(trabajador, out var suya) && suya == g.EmpresaId)))));
        if (generados.Count == 0) return [];

        var deQuien = generados.Select(g =>
        {
            var version = versiones.GetValueOrDefault(g.PlantillaDocumentoVersionId);
            return (g.DocumentoId, CentroId: g.CentroId ?? version?.CentroId, ClienteEmpresarialId: g.CentroId is null ? version?.ClienteEmpresarialId : null);
        }).ToList();
        var centroIds = deQuien.Where(g => g.CentroId != null).Select(g => g.CentroId!.Value).Distinct().ToList();
        var propios = destinos.Count == 0
            ? []
            : (await centrosContext.Centros.ConIdDeClienteEmpresarial()
                .Where(c => centroIds.Contains(c.Centro.Id) && destinos.Contains(c.ClienteEmpresarialId))
                .Select(c => c.Centro.Id)
                .ToListAsync(cancellationToken)).ToHashSet();

        return deQuien
            .Where(g => !(g.CentroId is { } centro && propios.Contains(centro)) && !(g.ClienteEmpresarialId is { } destino && destinos.Contains(destino)))
            .Select(g => g.DocumentoId).ToHashSet();
    }
}
