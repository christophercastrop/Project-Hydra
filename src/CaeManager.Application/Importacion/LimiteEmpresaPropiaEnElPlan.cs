using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Domain.Empresas;

namespace CaeManager.Application.Importacion;

/// <summary>
/// El límite de Empresa propia (D-P11) sobre la vista previa de la plantilla CAE completa: pregunta a
/// <see cref="ILimiteEmpresaPropia"/>, la misma pieza que usa la confirmación, y quita del plan lo que ella omitiría.
/// Se aplica DESPUÉS de <see cref="RecorteDeAnalisisAlAmbito"/>: ahí una Empresa fuera del ámbito y una inexistente ya
/// son indistinguibles, así que la respuesta no sirve para averiguar cuál de las dos es.
/// </summary>
public class LimiteEmpresaPropiaEnElPlan(
    ILimiteEmpresaPropia limiteEmpresaPropia, IAutorizacionEscrituraEfectiva autorizacion, IEmpresaRepository empresas)
{
    /// <summary>
    /// Las identidades de Empresa del Tenant propietario, con las de la Papelera, para que una razón social ocupada no
    /// gaste el límite. Solo con autoridad Total: con autoridad acotada la vista previa diría que existe algo que quien
    /// importa no puede ver.
    /// </summary>
    public async Task<CatalogoIdentidadesEmpresa?> IdentidadesParaLaVistaPreviaAsync(CancellationToken cancellationToken) =>
        await autorizacion.ObtenerAutoridadCargaMasivaAsync(cancellationToken) == AutoridadCargaMasiva.Total
            ? await CatalogoIdentidadesEmpresa.CargarAsync(empresas, cancellationToken)
            : null;

    public async Task<PlanImportacionDto> AplicarAsync(PlanImportacionDto plan, CancellationToken cancellationToken)
    {
        var admitidas = new List<EmpresaImportadaDto>();
        var rechazadas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var omitidos = new List<ItemImportacionDto>(plan.Omitidos);
        var nuevas = 0;
        var limiteRechazado = false;
        var identidades = plan.Empresas.Any(e => !e.YaExiste)
            ? await IdentidadesParaLaVistaPreviaAsync(cancellationToken)
            : null;

        foreach (var empresa in plan.Empresas)
        {
            if (!empresa.YaExiste)
            {
                if (identidades?.ComprobarRazonSocial(empresa.RazonSocial) is { } ocupada)
                {
                    rechazadas.Add(empresa.RazonSocial);
                    omitidos.Add(new ItemImportacionDto(empresa.Hoja, empresa.Fila, empresa.RazonSocial, ocupada.Mensaje));
                    continue;
                }

                if (await limiteEmpresaPropia.ComprobarAltaAsync(nuevas, esIntento: false, cancellationToken) is { } limite)
                {
                    limiteRechazado = true;
                    rechazadas.Add(empresa.RazonSocial);
                    omitidos.Add(new ItemImportacionDto(empresa.Hoja, empresa.Fila, empresa.RazonSocial, limite.Mensaje));
                    continue;
                }

                nuevas++;
            }

            admitidas.Add(empresa);
        }

        if (rechazadas.Count == 0) return plan;

        // Un Trabajador que ya existe no necesita que se cree su Empresa; uno nuevo, sí, y con él caen sus filas.
        var sinEmpresa = plan.Trabajadores.Where(t => !t.YaExiste && rechazadas.Contains(t.RazonSocialEmpresa)).ToList();
        var dnisSinEmpresa = sinEmpresa.Select(t => t.Dni).ToHashSet(StringComparer.OrdinalIgnoreCase);
        omitidos.AddRange(sinEmpresa.Select(t => new ItemImportacionDto(
            t.Hoja, t.Fila, $"{t.Nombre} {t.Apellidos} ({t.Dni})",
            $"La empresa «{t.RazonSocialEmpresa}» no se va a crear; un trabajador no puede darse de alta sin la empresa a la que pertenece.")));
        // Sus documentos y asignaciones son otras filas (u otra hoja): cada una se cuenta, no desaparece (DCR-12 B).
        omitidos.AddRange(plan.Documentos.Where(d => dnisSinEmpresa.Contains(d.Dni)).Select(d => new ItemImportacionDto(
            d.Hoja, d.Fila, $"{d.Dni} — {d.NombreTipoDocumento}",
            "El trabajador de este documento no se va a dar de alta porque su empresa no se va a crear.")));
        omitidos.AddRange(plan.Asignaciones.Where(a => dnisSinEmpresa.Contains(a.Dni)).Select(a => new ItemImportacionDto(
            a.Hoja, a.Fila, $"{a.Dni} — {a.NombreCentro}",
            "El trabajador de esta asignación no se va a dar de alta porque su empresa no se va a crear.")));

        return plan with
        {
            Empresas = admitidas,
            Trabajadores = [.. plan.Trabajadores.Where(t => !dnisSinEmpresa.Contains(t.Dni))],
            Documentos = [.. plan.Documentos.Where(d => !dnisSinEmpresa.Contains(d.Dni))],
            Asignaciones = [.. plan.Asignaciones.Where(a => !dnisSinEmpresa.Contains(a.Dni))],
            Omitidos = omitidos,
            LimiteEmpresaRechazado = limiteRechazado,
        };
    }
}
