using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Retencion;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Retencion;

/// <summary>Un Documento con su plazo cumplido y el plazo efectivo, en años, con el que se decidió.</summary>
public sealed record CandidatoPurgaDocumento(Guid DocumentoId, int Anios);

/// <summary>
/// Qué Documentos han cumplido su plazo de conservación (decisión del 2026-11-18), resuelto en SQL:
/// <list type="bullet">
/// <item>plazo efectivo = el del tipo de documento ?? el del Tenant propietario;</item>
/// <item>inicio = <see cref="CriterioInicioRetencion.EventoMasTemprano"/> entre el evento propio del Documento
/// (<see cref="CalculadoraRetencionDocumento.EventoDelDocumento"/>: vencimiento ?? emisión), su sustitución
/// (<see cref="Documento.SustituidoEnUtc"/>, por su día de negocio en Europe/Madrid, <see cref="DiaDeNegocio"/>) y, en
/// un Documento de Trabajador, el cese. Hay cese cuando el Trabajador consta de baja en su Empresa
/// (<see cref="Trabajador.FechaBajaEmpresa"/>), está en la papelera o ya se anonimizó, y no le queda ninguna Asignación
/// activa; cuenta desde la más tardía entre la baja en la Empresa, el envío a la papelera, la última
/// <see cref="Asignacion.FechaBaja"/>, el fin de la última Visita no cancelada en la que sigue incluido
/// (<see cref="FinDeVisitaDeTrabajador"/>), también si es futura, y la emisión del Documento, que puede ser posterior al
/// cese. Si la anonimización suprimió la baja, solo se puede acreditar que esta fue anterior o simultánea a la
/// anonimización. Se exige que esa cota también haya pasado el corte. La Visita solo aporta fecha y por sí sola no es un
/// cese. Terminar todas las Asignaciones no basta: puede seguir contratado y volver a otra obra;</item>
/// <item>purgable si inicio ≤ hoy − plazo.</item>
/// </list>
/// Como el plazo solo puede valer de 1 a 5 años (<see cref="PlazoRetencionDocumentos"/>), cada valor lleva su corte
/// precalculado y la consulta elige el suyo: no hay aritmética de fechas sobre columnas que dependa del traductor, y
/// un plazo fuera de rango que se colara en la base no casa con ninguna rama y no purga nada (falla cerrado).
/// <c>CriterioPurgaDocumentosTests</c> comprueba que coincide con <see cref="CalculadoraRetencionDocumento.PuedePurgarse"/>
/// cuando el cese es posterior a la emisión. Qué cuenta como cese, y que un Documento emitido después cuente desde su
/// emisión, se decide aquí: la calculadora recibe la fecha ya resuelta.
/// <para>
/// Lo usan la detección, para proponer, y la ejecución, sobre la lista propuesta (R4): lo que la detección no propuso
/// no se purga, y lo propuesto que hoy ya no cumple el plazo (vigencia corregida, plazo alargado, reingreso) se conserva.
/// </para>
/// <para>
/// No acota por Tenant propietario ni por anonimizado: lo hace quien llama, sobre las cinco fuentes que pasa.
/// </para>
/// </summary>
public static class CriterioPurgaDocumentos
{
    /// <summary>El plazo del Tenant propietario; sin fila de configuración, el de por defecto (R2).</summary>
    public static async Task<int> PlazoDelTenantAsync(
        IQueryable<ParametroSistema> parametros, Guid tenantId, CancellationToken cancellationToken) =>
        await parametros
            .Where(p => p.TenantId == tenantId)
            .Select(p => (int?)p.AniosRetencionDocumentos)
            .FirstOrDefaultAsync(cancellationToken) ?? PlazoRetencionDocumentos.PorDefecto;

    public static IQueryable<CandidatoPurgaDocumento> Candidatos(
        IQueryable<Documento> documentos, IQueryable<TipoDocumento> tipos, IQueryable<Trabajador> trabajadores,
        IQueryable<Asignacion> asignaciones, IQueryable<FinDeVisitaDeTrabajador> finesDeVisita, int aniosTenant, DateOnly hoy) =>
        Cumplidos(documentos, tipos, trabajadores, asignaciones, finesDeVisita, aniosTenant, hoy)
            .Select(x => new CandidatoPurgaDocumento(x.Documento.Id, x.Anios));

    /// <summary>Los mismos Documentos que <see cref="Candidatos"/>, como entidades, para componer en la ejecución.</summary>
    public static IQueryable<Documento> Purgables(
        IQueryable<Documento> documentos, IQueryable<TipoDocumento> tipos, IQueryable<Trabajador> trabajadores,
        IQueryable<Asignacion> asignaciones, IQueryable<FinDeVisitaDeTrabajador> finesDeVisita, int aniosTenant, DateOnly hoy) =>
        Cumplidos(documentos, tipos, trabajadores, asignaciones, finesDeVisita, aniosTenant, hoy).Select(x => x.Documento);

    private static IQueryable<Fila> Cumplidos(
        IQueryable<Documento> documentos, IQueryable<TipoDocumento> tipos, IQueryable<Trabajador> trabajadores,
        IQueryable<Asignacion> asignaciones, IQueryable<FinDeVisitaDeTrabajador> finesDeVisita, int aniosTenant, DateOnly hoy)
    {
        var (c1, s1) = Corte(hoy, 1);
        var (c2, s2) = Corte(hoy, 2);
        var (c3, s3) = Corte(hoy, 3);
        var (c4, s4) = Corte(hoy, 4);
        var (c5, s5) = Corte(hoy, 5);

        return documentos
            .Join(tipos, d => d.TipoDocumentoId, t => t.Id, (d, t) => new { Documento = d, Anios = t.AniosRetencionDocumentos ?? aniosTenant })
            .Where(x => x.Anios >= 1 && x.Anios <= 5)
            .Select(x => new Fila
            {
                Documento = x.Documento,
                Evento = x.Documento.FechaVencimiento ?? x.Documento.FechaEmision,
                Sustitucion = x.Documento.SustituidoEnUtc,
                Anios = x.Anios,
                Corte = x.Anios == 1 ? c1 : x.Anios == 2 ? c2 : x.Anios == 3 ? c3 : x.Anios == 4 ? c4 : c5,
                CorteUtc = x.Anios == 1 ? s1 : x.Anios == 2 ? s2 : x.Anios == 3 ? s3 : x.Anios == 4 ? s4 : s5,
            })
            .Where(x => x.Evento <= x.Corte || x.Sustitucion < x.CorteUtc ||
                // Cesado, y ni sus fechas ni la emisión del Documento posteriores al corte: cuenta la más tardía.
                (x.Documento.FechaEmision <= x.Corte && trabajadores.Any(t => t.Id == x.Documento.TrabajadorId
                        && (t.FechaBajaEmpresa != null || t.EliminadoEnUtc != null || t.AnonimizadoEnUtc != null)
                        && (t.AnonimizadoEnUtc == null || t.AnonimizadoEnUtc < x.CorteUtc)
                        && (t.FechaBajaEmpresa == null || t.FechaBajaEmpresa <= x.Corte)
                        && (t.EliminadoEnUtc == null || t.EliminadoEnUtc < x.CorteUtc))
                    && !asignaciones.Any(a => a.TrabajadorId == x.Documento.TrabajadorId
                        && (a.FechaBaja == null || a.FechaBaja > x.Corte))
                    && !finesDeVisita.Any(f => f.TrabajadorId == x.Documento.TrabajadorId && f.FechaFin > x.Corte)));
    }

    /// <summary>
    /// El corte de un plazo y su equivalente para la sustitución: una sustitución cuyo día de negocio (Europe/Madrid)
    /// es ≤ corte es la que ocurrió antes de la medianoche de Madrid del día siguiente al corte, expresada en UTC. Ese
    /// límite cae antes que la medianoche UTC, así que, frente a contar por la fecha UTC, el desvío es hacia conservar.
    /// </summary>
    private static (DateOnly Corte, DateTime SustituidoAntesDeUtc) Corte(DateOnly hoy, int anios)
    {
        var corte = hoy.AddYears(-anios);
        return (corte, CriterioPurgaTrabajadores.FinDelDiaEnUtc(corte));
    }

    private sealed class Fila
    {
        public required Documento Documento { get; init; }
        public required DateOnly Evento { get; init; }
        /// <summary>Cuándo se sustituyó el Documento (<see cref="Documento.SustituidoEnUtc"/>), o null.</summary>
        public required DateTime? Sustitucion { get; init; }
        public required int Anios { get; init; }
        /// <summary>El corte de <see cref="Anios"/> como fecha, para lo que se guarda por día.</summary>
        public required DateOnly Corte { get; init; }
        /// <summary>El mismo corte como instante, para lo que se guarda en UTC.</summary>
        public required DateTime CorteUtc { get; init; }
    }
}
