using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Inbound.Configuracion;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Caducidades;

/// <summary>Qué hizo una pasada del emisor sobre un Tenant propietario.</summary>
/// <param name="CadenaApagada">El interruptor de C-1 de ese Tenant está apagado: no se leyó ni se emitió nada.</param>
/// <param name="YaEmitidos">Hechos que la regla pide hoy y la bandeja ya tenía (una pasada repetida el mismo día da todos aquí).</param>
public readonly record struct ResultadoEmisionCaducidades(bool CadenaApagada, int Caducados, int PorVencer, int YaEmitidos)
{
    public static ResultadoEmisionCaducidades Apagada => new(true, 0, 0, 0);
}

/// <summary>
/// Servicio diario de caducidades de Inbound (IN-42) para <b>un</b> Tenant propietario: con el día de negocio que le pasa quien
/// lo orquesta, recorre lo que el Tenant TCE exige con <see cref="ValoracionCumplimientoInbound"/>. Solo cuentan los
/// Trabajadores con asignación confirmada y vigente. Registra en la bandeja de salida transaccional un
/// <see cref="DocumentoCaducado"/> o un <see cref="DocumentoPorVencer"/> por cada requisito al que le
/// toca (<see cref="ReglaCaducidadInbound"/>). Lo llama el servicio de fondo con el Actor Sistema, un
/// <c>AmbitoTenantExplicito</c> y un scope por Tenant.
///
/// <para>
/// <b>Idempotente.</b> Cada hecho lleva una clave determinista (<see cref="ClavesDeCaducidadInbound"/>); antes de registrar se
/// descartan las que la bandeja ya tiene (<see cref="IClavesDeBandejaSalida"/>), así que repetir la pasada, el mismo día o
/// otro, no duplica. El índice único (Tenant, Tipo, Clave) es la última barrera si dos réplicas coincidieran.
/// </para>
///
/// <para>
/// <b>Interruptor.</b> Solo emite si C-1 (<see cref="CadenaInbound.DocumentoCaducado"/>) de la configuración IN-40 del Tenant no
/// está <see cref="ModoCadena.Apagada"/>. «Solo proponer» también emite: el hecho de que un documento caducó no es una acción;
/// el modo gobierna lo que hagan las reacciones suscritas. Sin fila guardada vale la omisión, Apagada.
/// </para>
///
/// <para>
/// <b>Alcance de datos.</b> El proceso es de la plataforma y no tiene actor con Asignación de Cartera: lee el Tenant propietario
/// entero (la RLS y el filtro de EF siguen acotando al Tenant del ámbito), como el resumen diario de alertas de vencimiento
/// (<c>null</c> en las listas de cartera). Lo hace con <see cref="AlcanceTenantEnteroDeProceso"/>, que solo contesta «sin
/// recorte» a las dos preguntas que hace la valoración y falla en cualquier otra. Por eso solo puede resolverlo o instanciarlo
/// <c>CaducidadesInboundHostedService</c> (guarda de arquitectura <c>AlcanceDeTenantEnteroSoloEnTrabajosDeFondoTests</c>): es
/// pública, y no <c>internal</c>, para no abrir <c>InternalsVisibleTo</c> de Application hacia Infrastructure por una sola clase.
/// </para>
///
/// <para>
/// <b>Tipos que revelan salud: sin hecho, pendiente de decisión de producto (hecho neutro).</b> Para un requisito cuyo tipo
/// revela salud (art. 9 RGPD) no se emite ningún hecho, ni <see cref="DocumentoCaducado"/> ni <see cref="DocumentoPorVencer"/>:
/// que exista el hecho ya diría que ese certificado venció o está a punto, y qué se puede decir sin delatar la conclusión
/// médica es decisión de producto. Falla cerrado, como las demás superficies, que ocultan la causa
/// (<c>EvaluadorAptitudInbound</c> y el selector de reclamación IN-52a).
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) La unidad es el requisito por sujeto y contrato de acceso; el selector de
/// reclamación, en cambio, valora por Participación vigente. El valorador
/// devuelve el vencimiento del documento que fija el resultado, no su identificador. Un documento nuevo con otro vencimiento da
/// otra clave. (2) No aplica el filtro IN-D7 del selector (lo subido sin validar no se reclama): el hecho es que vence, y qué
/// hacer si ya hay una renovación subida es de la reacción. (3) Al activar C-1 en un Tenant con documentos vencidos de antes,
/// la primera pasada emite solo la fase actual de cada vencido aún exigible, sin reconstruir días cerrados. (4) El
/// «No aplica» persistido (<c>ExcepcionRequisito</c>, B-16) ya lo aplica el valorador: un requisito marcado no caduca ni avisa
/// desde que se marca (Q11), y los hechos que ya se emitieron antes de marcarlo no se retiran.
/// </para>
/// </summary>
public sealed class EmisorCaducidadesInbound(
    IConfiguracionInboundQueryContext configuracion,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IClavesDeBandejaSalida clavesRegistradas,
    IBandejaSalidaEventos bandejaSalida,
    IUnitOfWork unidadDeTrabajo)
{
    /// <summary>Hechos por guardado: una pasada grande no es una sola transacción enorme.</summary>
    public const int EventosPorGuardado = 500;

    public async Task<ResultadoEmisionCaducidades> EmitirAsync(DateOnly hoy, CancellationToken cancellationToken)
    {
        var guardada = await configuracion.ConfiguracionesInboundTenant.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var modo = (guardada ?? ConfiguracionInboundTenant.PorOmision()).ModoDe(CadenaInbound.DocumentoCaducado);
        if (modo == ModoCadena.Apagada)
            return ResultadoEmisionCaducidades.Apagada;

        var pedidos = (await CalcularAsync(hoy, cancellationToken))
            .DistinctBy(e => (e.Tipo, e.ClaveIdempotencia))
            .ToList();

        var nuevos = new List<IEventoDominio>();
        foreach (var grupo in pedidos.GroupBy(e => e.Tipo))
        {
            var yaEstan = await clavesRegistradas.YaRegistradasAsync(
                grupo.Key, grupo.Select(e => e.ClaveIdempotencia).ToList(), cancellationToken);
            nuevos.AddRange(grupo.Where(e => !yaEstan.Contains(e.ClaveIdempotencia)));
        }

        foreach (var lote in nuevos.Chunk(EventosPorGuardado))
        {
            foreach (var evento in lote)
                bandejaSalida.Registrar(evento);
            await unidadDeTrabajo.SaveChangesAsync(cancellationToken);
        }

        return new ResultadoEmisionCaducidades(
            CadenaApagada: false,
            Caducados: nuevos.Count(e => e is DocumentoCaducado),
            PorVencer: nuevos.Count(e => e is DocumentoPorVencer),
            YaEmitidos: pedidos.Count - nuevos.Count);
    }

    /// <summary>Los hechos que la regla pide para <paramref name="hoy"/>, con o sin emisión previa.</summary>
    private async Task<List<IEventoDominio>> CalcularAsync(DateOnly hoy, CancellationToken cancellationToken)
    {
        var alcance = new AlcanceTenantEnteroDeProceso();
        var confirmadas = evidenciasContext.EvidenciasDeTrabajadoresParaCaducidades(hoy);
        var eventos = new List<IEventoDominio>();
        foreach (var centroId in await ValoracionCumplimientoInbound.CentrosDelUniversoAsync(contratosContext, alcance, hoy, cancellationToken))
        {
            var contratos = await ValoracionCumplimientoInbound.ValorarCentroAsync(
                contratosContext, evidenciasContext, plantillasContext, tiposContext, alcance, centroId, hoy,
                confirmadas, cancellationToken);
            foreach (var (contrato, requisitos) in contratos)
            {
                foreach (var r in requisitos)
                {
                    // Art. 9 RGPD: un tipo que revela salud no emite nada (ver el resumen de la clase).
                    if (r.Valorado.RevelaSalud)
                        continue;

                    var resultado = r.Valorado.Resultado;
                    if (ReglaCaducidadInbound.Clasificar(
                            resultado.Estado, resultado.Causa, resultado.Vencimiento, r.Valorado.NoAplica,
                            resultado.ContratoAjenoId is not null, hoy) is not { } caducidad
                        || resultado.Vencimiento is not { } vence)
                        continue;

                    var clave = ClavesDeCaducidadInbound.De(contrato.Id, r.TrabajadorOrigenId, r.TipoDocumentoId, vence, caducidad);
                    eventos.Add(caducidad.Tipo == TipoCaducidadInbound.Caducado
                        ? new DocumentoCaducado(
                            contrato.Id, contrato.CentroId, r.TipoDocumentoId, r.Valorado.Sujeto,
                            r.TrabajadorOrigenId, vence, caducidad.EnTolerancia, clave)
                        : new DocumentoPorVencer(
                            contrato.Id, contrato.CentroId, r.TipoDocumentoId, r.Valorado.Sujeto,
                            r.TrabajadorOrigenId, caducidad.Ola!.Value, vence, clave));
                }
            }
        }

        return eventos;
    }
}

/// <summary>
/// El «alcance de datos» de un proceso de la plataforma sobre el Tenant propietario del ámbito: sin recorte por Asignación de
/// Cartera, porque no hay actor que la tenga. Solo contesta a lo que pregunta <see cref="ValoracionCumplimientoInbound"/>
/// (Clientes empresariales y Centros visibles: <c>null</c>, sin recorte); todo lo demás lanza, para que ningún código nuevo lea
/// por esta vía algo que no se decidió. No concede nada que la RLS y el filtro del Tenant no acoten ya, y no se registra en DI:
/// solo lo instancia <see cref="EmisorCaducidadesInbound"/>.
/// </summary>
internal sealed class AlcanceTenantEnteroDeProceso : IAlcanceDatosService
{
    public Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    public Task<bool> TieneAccesoTotalAsync(CancellationToken cancellationToken = default) => NoSoportado<bool>();
    public Task<bool> OperaDesdeElLadoDeGestionAsync(CancellationToken cancellationToken = default) => NoSoportado<bool>();
    public Task<IReadOnlyCollection<Guid>> ObtenerDocumentoIdsHechosParaOtroClienteAsync(CancellationToken cancellationToken = default) => NoSoportado<IReadOnlyCollection<Guid>>();
    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken = default) => NoSoportado<IReadOnlyList<Guid>?>();
    public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default) => NoSoportado<IReadOnlyList<Guid>?>();
    public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default) => NoSoportado<IReadOnlyList<Guid>?>();
    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default) => NoSoportado<IReadOnlyList<Guid>?>();
    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsParaGestionAsync(CancellationToken cancellationToken = default) => NoSoportado<IReadOnlyList<Guid>?>();
    public Task<bool> SubcontrataEliminadaParaGestionVisibleAsync(Guid subcontrataId, CancellationToken cancellationToken = default) => NoSoportado<bool>();
    public Task<bool> VehiculoEliminadoVisibleAsync(Guid? empresaId, Guid? empresaSubcontratistaId, CancellationToken cancellationToken = default) => NoSoportado<bool>();
    public Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default) => NoSoportado<IReadOnlyList<Guid>?>();
    public Task<IReadOnlyList<Guid>?> ObtenerVehiculoIdsVisiblesAsync(CancellationToken cancellationToken = default) => NoSoportado<IReadOnlyList<Guid>?>();
    public Task<bool> ConexionIntegracionVisibleAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) => NoSoportado<bool>();

    private static Task<T> NoSoportado<T>() =>
        throw new NotSupportedException("El proceso diario de caducidades solo lee Clientes empresariales y Centros sin recorte de cartera.");
}
