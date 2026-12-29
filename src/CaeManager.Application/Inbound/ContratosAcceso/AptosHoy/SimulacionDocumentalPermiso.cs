using System.Collections.Immutable;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>Los identificadores corresponden a requisitos de la plantilla de la Actividad, nunca a documentos del Trabajador.</summary>
public sealed record SimulacionDocumentalPermiso(Guid ActividadId, TipoPermisoTrabajo Tipo,
    ImmutableArray<Guid> Formacion, ImmutableArray<Guid> EntregaEpi)
{
    internal static SimulacionDocumentalPermiso Desde(ReglaDocumentalPermisoCentro regla) =>
        new(regla.ActividadId, regla.Tipo, [.. regla.Formacion], [.. regla.EntregaEpi]);

    internal bool Valida => ActividadId != Guid.Empty && Enum.IsDefined(Tipo)
        && !Formacion.IsDefault && !EntregaEpi.IsDefault && Formacion.Length <= ReglaDocumentalPermisoCentro.MaximoPorGrupo
        && EntregaEpi.Length <= ReglaDocumentalPermisoCentro.MaximoPorGrupo
        && !Formacion.Contains(Guid.Empty) && !EntregaEpi.Contains(Guid.Empty)
        && Formacion.Concat(EntregaEpi).Distinct().Count() == Formacion.Length + EntregaEpi.Length;
}

public enum EstadoDocumentalPermiso { SinConfigurar, RevisarSeleccion, Pendiente, VigenteHoy }

/// <summary>Resultado provisional del cotejo documental. No concede un permiso ni acredita las condiciones en campo.</summary>
public sealed record ResultadoSimulacionPermiso(TipoPermisoTrabajo Tipo, EstadoDocumentalPermiso Formacion,
    EstadoDocumentalPermiso EntregaEpi);

internal sealed record CotejoPermiso(Guid ContratoId, Guid ParticipacionId, Guid TrabajadorId,
    SimulacionDocumentalPermiso Seleccion)
{
    internal ResultadoSimulacionPermiso Evaluar(ExigenciasDelCentro exigencias, ParticipacionContratoAcceso participacion,
        List<IEvidenciaValorable> propias, DateOnly dia)
    {
        var niveles = exigencias.Pedidos(ContratoId, null, EntidadRequisito.Trabajador, TrabajadorId)
            .SelectMany(p => p.Niveles)
            .Where(n => n.Capa == TipoPlantillaRequisitos.PorActividad && n.Requisito is not null)
            .ToDictionary(n => n.Requisito!.Id);
        return new(Seleccion.Tipo, Revisar(Seleccion.Formacion, GrupoTipoDocumento.FormacionPrl),
            Revisar(Seleccion.EntregaEpi, GrupoTipoDocumento.InformacionYEpi));

        EstadoDocumentalPermiso Revisar(ImmutableArray<Guid> ids, GrupoTipoDocumento grupo)
        {
            if (ids.IsEmpty)
                return EstadoDocumentalPermiso.SinConfigurar;
            var pedidos = new List<RequisitoExigido>();
            foreach (var id in ids)
            {
                if (!niveles.TryGetValue(id, out var nivel)
                    || !exigencias.EsDeActividad(ContratoId, id, Seleccion.ActividadId)
                    || exigencias.Tipo(nivel.Requisito!.TipoDocumentoId) is not { Archivado: false } tipo
                    || tipo.Grupo != grupo || exigencias.ReservadoEnPrevia(nivel, propias)
                    || nivel.TiposQueLoCubren.Any(t => exigencias.Tipo(t)?.Grupo != grupo))
                    return EstadoDocumentalPermiso.RevisarSeleccion;

                // Incluso si la plantilla admite tolerancia para entrar al Centro, el permiso exige vigencia.
                var exigido = new NivelRequisitoExigido(nivel.Vigencias, tipo.Nombre, 0, false,
                    nivel.TiposQueLoCubren, new HashSet<Guid>())
                {
                    RequisitoId = id,
                    Revalidaciones = exigencias.RevalidacionesDelPermiso,
                    ValidacionesMaterializadas = exigencias.ValidacionesMaterializadas,
                    AceptadaDesdeUtc = nivel.AceptadaDesdeUtc
                };
                pedidos.Add(new(tipo.Nombre, tipo.Id, [exigido]));
            }

            var valorados = ValoradorRequisitoInbound.Evaluar(pedidos, propias, dia, SujetoDelRequisitoInbound.Trabajador,
                participacion: participacion);
            return valorados.All(v => !v.NoAplica && !v.RevelaSalud && v.Resultado.Estado == EstadoAptitudInbound.Apto)
                ? EstadoDocumentalPermiso.VigenteHoy : EstadoDocumentalPermiso.Pendiente;
        }
    }
}
