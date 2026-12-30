using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Autorizacion;
using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

internal readonly record struct RegistroDelOriginal(bool Registrado, DateTime? Corte)
{
    // Antes de la lectura autorizada solo se sabe si cabe comprobar la fecha del original.
    public bool Cerrado => Registrado && Corte is null;
    public bool ImpideRegistro(DateTime subida) => Cerrado || subida <= Corte;

    public static async Task<RegistroDelOriginal> LeerAsync(
        IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
        IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos,
        Guid contratoId, Guid documentoId, CancellationToken ct)
    {
        var hoy = DiaDeNegocio.Hoy();
        var registros = await evidencias.EvidenciasInbound
            .Where(e => e.ContratoAccesoId == contratoId && e.DocumentoOrigenId == documentoId)
            .Select(ValoradorRequisitoInbound.ConPosibleBloqueoDeRevalidacion(
                (e, bloquea) => new
                {
                    e.TenantOrigenId,
                    e.SubidoEnUtc,
                    e.TipoDocumentoId,
                    e.TrabajadorOrigenId,
                    e.FechaEmision,
                    e.FechaVencimiento,
                    PosibleBloqueo = bloquea
                }))
            .ToListAsync(ct);
        if (registros.Count == 0)
            return default;
        if (registros is not [{ SubidoEnUtc: null } anterior])
            return new(true, null);

        var participaciones = await contratos.ContratosAcceso.AsNoTracking()
            .Where(c => c.Id == contratoId && c.TenantContratistaId == anterior.TenantOrigenId)
            .SelectMany(c => c.Participaciones.Where(p => p.TenantContratistaId == anterior.TenantOrigenId))
            .ToListAsync(ct);
        var vigentes = participaciones.Where(p => p.VigenteEn(hoy)).ToList();
        if (vigentes is not [{ CorteRequisitosEnUtc: { } corte }])
            return new(true, null);
        if (anterior.PosibleBloqueo)
        {
            var bloqueados = await ValoradorRequisitoInbound.BloqueadosPorVigenciaAsync(contratos, plantillas, tipos,
                [new(contratoId, documentoId, anterior.TipoDocumentoId, anterior.TrabajadorOrigenId,
                    anterior.FechaEmision, anterior.FechaVencimiento)], hoy, ct);
            if (bloqueados.Count > 0)
                return new(true, null);
        }

        return new(true, corte);
    }
}

/// <param name="TipoDocumentoId">Tipo del catálogo del Tenant del Cliente empresarial que elige el validador.</param>
/// <param name="Conclusion">
/// La conclusión transcrita del certificado de aptitud. Obligatoria si el tipo elegido y el del original son de «solo
/// conclusión de aptitud»; prohibida en cualquier otro caso.
/// </param>
/// <param name="FechasVistas">
/// Las fechas del Documento original que vio el Gestor CAE al dar el veredicto. La evidencia guarda las del original tal
/// como las lee el Command; si ya no son estas (el Tenant de la Empresa contratista las corrigió sin cambiar el
/// Documento), el veredicto no se registra y responde el conflicto de <see cref="ConcurrenciaOptimista"/>.
/// </param>
/// <param name="Rechazo">
/// El veredicto del Gestor CAE es Rechazar: la evidencia se registra y se rechaza en el mismo guardado, con su causa
/// tipificada y su motivo literal, y nunca queda Aceptada entre medias, y deja copia. Con
/// <paramref name="VeredictoId"/> materializa el veredicto previo (<see cref="RegistrarVeredictoInboundCommand"/>); sin él es un
/// rechazo firme. Para un certificado de aptitud con fechas incorrectas se usa <paramref name="Devolucion"/>.
/// </param>
/// <param name="VeredictoId">
/// B-22: la materialización del veredicto previo (<see cref="MaterializarVeredictosInboundCommand"/>). El veredicto tiene que
/// estar en ventana, haber pasado su plazo de Deshacer y decir lo mismo que el Command (par, tipo, fechas vistas y rechazo);
/// bajo el bloqueo de su fila, la huella del binario copiado tiene que ser la que vio el Gestor CAE. Lo puede materializar
/// quien lo dio o cualquier Gestor CAE con la capacidad de validar y el contrato en su cartera (DECISION_LOG 2026-12-12,
/// opción A), nunca bajo impersonación; la evidencia queda a nombre de quien dio el veredicto. La evidencia y la transición a
/// Materializado van en el mismo guardado, y el disparador de la base solo admite enlazar una evidencia que diga lo mismo
/// que el veredicto (<c>ConcedeEscrituraVeredictosInbound</c>). Sin él, el registro es firme y no se admite en un par con un veredicto en ventana
/// (<see cref="VeredictoInboundErrores.EnVentana"/>).
/// </param>
/// <param name="HuellaVista">
/// SHA-256, en hexadecimal y minúsculas, del archivo que se entregó completo al Gestor CAE antes de decidir. En un certificado de
/// aptitud es la del que tenía descargado cuando eligió la conclusión, no la del último que pidió: una conclusión elegida con un
/// archivo no vale para otro. Obligatoria en todo registro firme, validado o rechazado. Si falta, o si no es la del original que se
/// copiaría porque el Tenant de la Empresa contratista cambió el archivo sin cambiar sus fechas, no se registra nada y responde
/// <see cref="EvidenciaInboundErrores.OriginalNoExaminado"/> en el certificado y <see cref="VeredictoInboundErrores.ArchivoNoExaminado"/>
/// en los demás. Con <paramref name="VeredictoId"/> va nula: vale la que guardó el veredicto.
/// </param>
/// <param name="Devolucion">Motivo fijo de devolución por fechas, sin conclusión ni copia.</param>
[AreaDelEncargo("ContratosAcceso")]
public record RegistrarEvidenciaInboundCommand(
    Guid ContratoAccesoId, Guid DocumentoOrigenId, Guid TipoDocumentoId, ConclusionAptitud? Conclusion,
    FechasDocumentoVistas FechasVistas, RechazoInicialEvidenciaInbound? Rechazo = null, Guid? VeredictoId = null,
    string? HuellaVista = null, DevolucionCertificadoInbound? Devolucion = null)
    : ICommand<Guid>, IComandoInbound
{
    public RevisionValidacionInbound Revision { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public VisualizacionInbound? Visualizacion { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public NumeroIdentidadVisto? IdentidadVista { get; init; }

    // La conclusión se transcribe en un registro firme: ni un rechazo ni un veredicto previo la llevan.
    internal bool ConclusionFueraDeLugar => Conclusion is not null && (Rechazo is not null || VeredictoId is not null);
}

/// <summary>Quien devuelve debe comprobar que el certificado no declara «No apto».</summary>
public sealed record DevolucionCertificadoInbound(MotivoDevolucionCertificado Motivo, bool DeclaraQueNoDiceNoApto);

/// <summary>Emisión y vencimiento del Documento original tal como se mostraron al Gestor CAE.</summary>
public record FechasDocumentoVistas(DateOnly Emision, DateOnly? Vencimiento)
{
    internal bool CoincidenCon(DateOnly emision, DateOnly? vencimiento) => Emision == emision && Vencimiento == vencimiento;
}

/// <summary>Causa tipificada y motivo literal de un rechazo, los dos obligatorios, como en <see cref="RechazarEvidenciaInboundCommand"/>.</summary>
public record RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound Causa, string Motivo);

public class RegistrarEvidenciaInboundCommandValidator : AbstractValidator<RegistrarEvidenciaInboundCommand>
{
    public RegistrarEvidenciaInboundCommandValidator()
    {
        RuleFor(c => c.FechasVistas).NotNull();
        RuleFor(c => c.Conclusion).Must((comando, _) => !comando.ConclusionFueraDeLugar)
            .WithMessage("La conclusión de aptitud no admite un rechazo ni un veredicto previo.");
        When(c => c.Devolucion is not null, () =>
        {
            RuleFor(c => c.Devolucion!.Motivo).IsInEnum().WithMessage("El motivo de la devolución no es válido.");
            // Falte o sea falsa, la respuesta es la misma: que el certificado diga «No apto» no se escribe en ningún sitio.
            RuleFor(c => c.Devolucion!.DeclaraQueNoDiceNoApto).Equal(true).WithMessage("Falta la declaración.");
            RuleFor(c => c).Must(c => c.Conclusion is null && c.Rechazo is null && c.VeredictoId is null)
                .WithMessage("Una devolución solo lleva su motivo.");
        });
        When(c => c.Rechazo is not null, () =>
        {
            // El handler comprueba el veredicto previo y exige que coincidan la causa y el motivo.
            RuleFor(c => c.Rechazo!.Causa).IsInEnum()
                .Must((comando, causa) => causa != CausaRechazoEvidenciaInbound.Incompleto || comando.VeredictoId is not null)
                .WithMessage("La causa del rechazo no es válida.");
            RuleFor(c => c.Rechazo!.Motivo).NotEmpty().WithMessage("Indica el motivo del rechazo.")
                .MaximumLength(EvidenciaInbound.LongitudMaximaMotivoRechazo);
        });
    }
}

/// <summary>
/// Registra la copia de evidencia validada de un Documento original del Tenant de la Empresa contratista (Inbound M1,
/// PR 4). El orden importa:
/// <list type="number">
/// <item>Autoridad de <see cref="LecturaInboundAutoridad"/> (rol que valida y cartera sobre el Cliente empresarial del
/// contrato); lo que no pasa, o no se ve, responde «no encontrado». También un registro sin veredicto previo con el Centro dado de
/// baja (<see cref="RecepcionDelCentro"/>).</item>
/// <item>Un registro por original y contrato. Solo se recupera una evidencia sin fecha de subida si el original
/// supera el corte vigente y no hay un «No apto» aceptado sin vencer. Se comprueba de nuevo bajo bloqueo.</item>
/// <item>B-22: sin <see cref="RegistrarEvidenciaInboundCommand.VeredictoId"/>, un par con un veredicto previo en ventana
/// responde <see cref="VeredictoInboundErrores.EnVentana"/>, antes de leer y otra vez con el Documento original bloqueado.
/// Con él, el veredicto tiene que ser materializable (vencido y con los mismos datos, de quien llama o de otro Gestor CAE),
/// se relee con su fila bloqueada y su huella tiene que ser la del binario copiado; una validación dada antes de que el contrato
/// pidiera un documento específico no se aplica (CA-16); la evidencia, a nombre de quien dio el
/// veredicto, y la transición van en el mismo guardado.</item>
/// <item>Lectura por <see cref="ILectorDocumentosInbound"/> fuera de la transacción que guarda el veredicto para conservar
/// su traza en el Tenant propietario. La comprobación final de fechas y de la referencia del binario bloquea la fila del
/// Documento hasta el fin de esa transacción.</item>
/// <item>Con un veredicto previo, si el original ya no se lista, la autorización sigue vigente y pasó
/// <see cref="PlazoSinOriginal"/> desde la primera ausencia anotada, <see cref="VeredictoInboundErrores.OriginalRetirado"/>. En los
/// demás casos sin original, «no encontrado».</item>
/// <item>D-12.2: si el veredicto es Validar, o si se materializa un veredicto previo (validación o rechazo), y hay
/// impersonación, <see cref="EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible"/> antes de leer nada
/// (<see cref="GuardaD12"/>).</item>
/// <item>D-12: si el veredicto es Validar y la lectura marca la versión como subida por quien lee
/// (<see cref="DocumentoInboundDto.SubidoPorQuienLee"/>), <see cref="EvidenciaInboundErrores.ValidaLoQueSubio"/> sin abrir
/// ni copiar nada. Rechazar sigue permitido.</item>
/// <item>Si las fechas del original ya no son las vistas (<see cref="RegistrarEvidenciaInboundCommand.FechasVistas"/>), el
/// conflicto de <see cref="ConcurrenciaOptimista"/>; si el tipo elegido no es del ámbito del sujeto del original (Trabajador o
/// Empresa), <see cref="EvidenciaInboundErrores.TipoNoEncontrado"/>. En los dos casos, sin abrir ni copiar nada.</item>
/// <item>El contrato tiene que pedir hoy ese tipo a ese sujeto, o uno al que es equivalente (<see cref="TiposPedidosInbound"/>),
/// para validar y para rechazar. Si no, el mismo <see cref="EvidenciaInboundErrores.TipoNoEncontrado"/>, también sin abrir ni
/// copiar nada. Si un certificado de aptitud tiene que estar pedido lo decide la base al entregarlo.</item>
/// <item>Un certificado de aptitud lleva la marca «solo conclusión de aptitud» en los dos tipos, el elegido y el del original.
/// Si solo la lleva uno, no se copia nada y el error dice qué hacer. Con las dos, exige la conclusión transcrita y el documento de
/// identidad del Trabajador. Un Documento de Empresa no la admite. Una conclusión con rechazo o con veredicto previo no llega
/// aquí: es un error de validación, antes de leer nada.</item>
/// <item>Sin veredicto previo, exige la huella del archivo que se entregó a quien decide
/// (<see cref="RegistrarEvidenciaInboundCommand.HuellaVista"/>). Si falta, no se abre el original; si no es la suya, no se copia.</item>
/// <item>En todos los casos se pide la apertura, y si su marca no coincide con la del listado, se aborta sin copiar.
/// Si coincide, se lee el binario del original con la clave de su Tenant propietario, se calcula su SHA-256, se copia al
/// almacenamiento del Tenant del Cliente empresarial y solo entonces se guarda la entidad. La copia se elimina si
/// el guardado queda descartado. Si el resultado de la confirmación es incierto, se conserva para proteger la evidencia.</item>
/// </list>
/// </summary>
public class RegistrarEvidenciaInboundCommandHandler(
    IContratosAccesoQueryContext contratosContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    ILectorDocumentosInbound lector,
    IAlmacenOriginalesInbound almacenOriginales,
    IFileStorageService almacen,
    IEvidenciaInboundRepository repositorio,
    IUnitOfWork unitOfWork,
    TimeProvider reloj,
    IEvidenciasInboundQueryContext evidenciasContext,
    ILogger<RegistrarEvidenciaInboundCommandHandler> logger, IAutorizacionInbound autorizacionInbound,
    IActorAuditoria actorAuditoria, ISerializacionFechasDocumentoOriginal serializacionFechas,
    IVeredictosInboundQueryContext veredictosContext, IVeredictoInboundRepository veredictos,
    IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>
{
    /// <summary>
    /// Cuánto espera un veredicto vencido, desde la primera ausencia confirmada de su Documento original
    /// (<see cref="VeredictoInbound.AusenciaConfirmadaDesdeUtc"/>), antes de responder
    /// <see cref="VeredictoInboundErrores.OriginalRetirado"/>. En la cola no se nota: un Documento que no se lista no sale en ella.
    /// </summary>
    public static readonly TimeSpan PlazoSinOriginal = TimeSpan.FromHours(24);

    public async Task<Result<Guid>> Handle(RegistrarEvidenciaInboundCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (request.VeredictoId is not null ? request.Revision != default
            : !request.Revision.Admite(request is { Rechazo: null, Devolucion: null }))
            return Result.Fallo<Guid>(VeredictoInboundErrores.RevisionInvalida);

        if (request.FechasVistas is null || request.Rechazo?.Causa == CausaRechazoEvidenciaInbound.Incompleto || request.ConclusionFueraDeLugar
            || request.Devolucion is not null)
            new RegistrarEvidenciaInboundCommandValidator().ValidateAndThrow(request);

        if (!await LecturaInboundAutoridad.PuedeLeerAsync(request.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken)
            || !await AdmiteEsteRegistroAsync(cancellationToken)
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);

        // D-12.2, antes de leer el otro Tenant: bajo impersonación no se valida (ver GuardaD12). Tampoco se materializa ningún
        // veredicto, sea validación o rechazo: la evidencia sale a nombre de quien lo dio, y bajo impersonación quien la
        // escribiría no es quien llama (B-22). El error no descarta el veredicto: queda en ventana para otra lectura.
        if ((request.Rechazo is null || request.VeredictoId is not null) && await GuardaD12.HayImpersonacionAsync(actorAuditoria))
            return Result.Fallo<Guid>(EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible);

        var contrato = await contratosContext.ContratosAcceso
            .Where(c => c.Id == request.ContratoAccesoId)
            .Select(c => new { c.TenantContratistaId, c.EmpresaContratistaId })
            .FirstOrDefaultAsync(cancellationToken);
        if (contrato?.TenantContratistaId is not { } tenantContratista)
            return Result.Fallo<Guid>(SinAutorizacion());

        var previo = await RegistroDelOriginal.LeerAsync(contratosContext, evidenciasContext, plantillasContext, tiposContext,
            request.ContratoAccesoId, request.DocumentoOrigenId, cancellationToken);
        if (previo.Cerrado)
            return Result.Fallo<Guid>(EvidenciaInboundErrores.YaRegistrada);

        // B-22, antes de leer el otro Tenant: el registro firme no se cruza con un veredicto en ventana del mismo par, y la
        // materialización solo vale para un veredicto vencido y que diga lo mismo que este Command.
        if (await ErrorDelVeredictoAsync(request, tenantContratista, cancellationToken) is { } errorPrevio)
            return Result.Fallo<Guid>(errorPrevio);

        var tipo = await tiposContext.TiposDocumento
            .Where(t => t.Id == request.TipoDocumentoId && !t.Archivado)
            .Select(t => new { t.SoloConclusionAptitud, t.AmbitoAplicacion })
            .FirstOrDefaultAsync(cancellationToken);
        if (tipo is null)
            return Result.Fallo<Guid>(EvidenciaInboundErrores.TipoNoEncontrado);

        var autorizacion = await lector.AutorizacionDelContratoAsync(request.ContratoAccesoId, cancellationToken);
        if (autorizacion is not { VigenteHoy: true })
            return Result.Fallo<Guid>(SinAutorizacion());

        var original = (await lector.DocumentosAutorizadosAsync(request.ContratoAccesoId, cancellationToken))
            .FirstOrDefault(d => d.DocumentoId == request.DocumentoOrigenId);
        if (original is null)
            return Result.Fallo<Guid>(await OriginalRetiradoAsync(request, cancellationToken)
                ? VeredictoInboundErrores.OriginalRetirado : EvidenciaInboundErrores.NoEncontrada);
        if (request.VeredictoId is { } listadoDe)
            await AusenciaDelOriginal.OlvidarAsync(listadoDe, veredictosContext, veredictos, unitOfWork, descarteCambios, cancellationToken);

        if (previo.ImpideRegistro(original.SubidoUtc))
            return Result.Fallo<Guid>(EvidenciaInboundErrores.YaRegistrada);

        // D-12: nadie valida la versión que subió él mismo, antes de abrir ni copiar nada. La marca la calcula la lectura
        // en la base con los dos autores de la versión (D-12.2) y un autor nulo no la enciende (D-12.1). Rechazar no se
        // bloquea: D-12 solo habla de Validar, y un rechazo no da por buena la documentación de nadie. Devolver un certificado sí:
        // declara que no dice «No apto».
        if (request.Rechazo is null && original.SubidoPorQuienLee)
            return Result.Fallo<Guid>(EvidenciaInboundErrores.ValidaLoQueSubio);

        // La evidencia copia las fechas del original: solo se registran si son las que vio quien da el veredicto.
        if (!request.FechasVistas!.CoincidenCon(original.FechaEmision, original.FechaVencimiento))
            return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        if (request is { Rechazo: null, Devolucion: null } && original.FechaEmision > DiaDeNegocio.Hoy(reloj))
            return Result.Fallo<Guid>(EvidenciaInboundErrores.EmisionFutura);

        // La conclusión de aptitud es de un Trabajador: un Documento de Empresa no la admite, y no es un problema de su
        // documento de identidad.
        if ((tipo.SoloConclusionAptitud || original.SoloConclusionAptitud) && original.TrabajadorId is null)
            return Result.Fallo<Guid>(EvidenciaInboundErrores.SoloConclusionNoAdmitida);

        // Con la marca en un solo lado no consta que sea un certificado: ni se copia como tal ni como un documento corriente.
        if (tipo.SoloConclusionAptitud != original.SoloConclusionAptitud)
            return Result.Fallo<Guid>(original.SoloConclusionAptitud
                ? EvidenciaInboundErrores.CertificadoSinTipoPropio : EvidenciaInboundErrores.CertificadoSinTipoDeOrigen);

        var soloConclusion = original.SoloConclusionAptitud;
        if (request.Devolucion is not null && !soloConclusion)
            return Result.Fallo<Guid>(EvidenciaInboundErrores.DevolucionSoloDeCertificado);
        if (request.Devolucion is null && soloConclusion != (request.Conclusion is not null))
            return Result.Fallo<Guid>(soloConclusion ? EvidenciaInboundErrores.FaltaConclusion : EvidenciaInboundErrores.ConclusionSobra);

        if (soloConclusion && original.FechaVencimiento < original.FechaEmision)
            return Result.Fallo<Guid>(EvidenciaInboundErrores.FechasInvertidas);

        // El tipo elegido tiene que admitir el sujeto del original: la lectura Inbound solo devuelve Documentos de un
        // Trabajador o de la Empresa propia, y un tipo de otro ámbito no acreditaría el requisito que se espera.
        if (tipo.AmbitoAplicacion != (original.TrabajadorId is null ? AmbitoAplicacion.Empresa : AmbitoAplicacion.Trabajador))
            return Result.Fallo<Guid>(EvidenciaInboundErrores.TipoNoEncontrado);

        // Solo se decide sobre lo que el contrato pide hoy a ese sujeto, o un equivalente. Vale para validar y para rechazar.
        if (!await TiposPedidosInbound.AdmiteDecisionAsync(contratosContext, plantillasContext, tiposContext, request.ContratoAccesoId,
                original, request.TipoDocumentoId, DiaDeNegocio.Hoy(reloj), cancellationToken, request.VeredictoId.HasValue))
            return Result.Fallo<Guid>(EvidenciaInboundErrores.TipoNoEncontrado);

        EvidenciaInbound.Sujeto sujeto;
        if (original.TrabajadorId is { } trabajadorId)
        {
            sujeto = new(trabajadorId, $"{original.TrabajadorNombre} {original.TrabajadorApellidos}".Trim(), original.TrabajadorDni);
        }
        else
        {
            // Documento de la Empresa propia del Tenant de la Empresa contratista: la lectura no trae sus datos, y el
            // sujeto es la Empresa contratista con la que este Tenant la representa en el contrato (su Empresa contraparte
            // local), no una FK hacia el otro Tenant.
            var empresa = await empresasContext.Empresas
                .Where(e => e.Id == contrato.EmpresaContratistaId)
                .Select(e => new { e.RazonSocial, e.Cif })
                .FirstOrDefaultAsync(cancellationToken);
            if (empresa is null)
                return Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);
            sujeto = new(null, empresa.RazonSocial, empresa.Cif);
        }

        // Cualquier documento de identidad no vacío (DNI, NIE o pasaporte): su formato es cosa de la ficha del Trabajador
        // en el Tenant de la Empresa contratista, no de esta copia.
        // Si el visor sí tenía número, la pérdida del dato se resuelve como conflicto bajo bloqueo.
        if (soloConclusion && string.IsNullOrWhiteSpace(sujeto.DocumentoIdentidad)
            && (request.Devolucion is not null || request.IdentidadVista?.CoincideCon(null) != false))
            return Result.Fallo<Guid>(EvidenciaInboundErrores.SinDocumentoIdentidad);

        // Antes de abrir el original: quien no lo ha recibido no deja una apertura en el Tenant de la Empresa contratista. La
        // materialización no trae huella propia: más abajo se compara la que guardó su veredicto.
        var noExaminado = soloConclusion ? EvidenciaInboundErrores.OriginalNoExaminado : VeredictoInboundErrores.ArchivoNoExaminado;
        if (request.HuellaVista is null && (soloConclusion || request.VeredictoId is null))
            return Result.Fallo<Guid>(noExaminado);

        if (request.Devolucion is not null && await YaSeLeyoNoAptoAsync(tenantContratista, original.DocumentoId, cancellationToken))
            return Result.Fallo<Guid>(EvidenciaInboundErrores.YaRegistrada);


        var procedencia = new EvidenciaInbound.Procedencia(
            request.ContratoAccesoId, tenantContratista, original.DocumentoId, autorizacion.AutorizacionId)
        {
            Revision = request.VeredictoId is null ? request.Revision : null
        };

        var conservarCopia = false;
        // Sin fila, el Documento ya no está en el alcance de una autorización aplicable (ILectorDocumentosInbound): puede ser
        // pasajero (la autorización o la cartera de hoy), así que al materializar responde «no encontrado» y el veredicto
        // sigue en ventana. Una fila sin referencia de archivo sí es un original sin archivo (EsDelTenantDelContrato, abajo).
        var archivo = await lector.ArchivoAutorizadoAsync(request.ContratoAccesoId, request.DocumentoOrigenId, cancellationToken);
        if (archivo is null)
            return Result.Fallo<Guid>(request.VeredictoId is null ? EvidenciaInboundErrores.OriginalSinArchivo : EvidenciaInboundErrores.NoEncontrada);

        // La marca de la apertura se lee en la misma sentencia que la da. Si no coincide con la del listado (el Tenant
        // propietario cambió la de su tipo entre las dos lecturas), no se copia: error genérico, sin decir qué cambió en el
        // otro Tenant. El bloqueo, más abajo, vuelve a exigir la misma marca.
        if (archivo.SoloConclusionAptitud != original.SoloConclusionAptitud)
            return Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);

        if (!OriginalesInbound.EsDelTenantDelContrato(archivo, tenantContratista))
            return Result.Fallo<Guid>(EvidenciaInboundErrores.OriginalSinArchivo);

        byte[] contenido;
        try
        {
            contenido = await OriginalesInbound.LeerAsync(almacenOriginales, archivo, cancellationToken);
        }
        // Al materializar se propaga como los demás fallos del almacén, también si el archivo no aparece: que el almacén no lo
        // entregue ahora no dice que se haya retirado, y el veredicto sigue en ventana.
        catch (Exception error) when (request.VeredictoId is null && AperturaDeArchivo.NoLlegoAAbrirse(error))
        {
            return Result.Fallo<Guid>(EvidenciaInboundErrores.OriginalSinArchivo);
        }

        var huella = Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();
        // La firma en campo cambia el archivo y conserva las fechas. Bajo el bloqueo se exige la misma referencia de archivo.
        if ((request.HuellaVista is { } vista && vista != huella)
            || (request is { VeredictoId: null, Rechazo: null }
                && request.Visualizacion?.Corresponde(usuarioId, request.DocumentoOrigenId, huella) != true))
            return Result.Fallo<Guid>(noExaminado);
        // B-22: un original que cambió desde el veredicto no llega a copiarse; bajo el bloqueo se vuelve a comprobar.
        if (request.VeredictoId is { } idVeredicto
            && await veredictosContext.VeredictosInbound.AnyAsync(v => v.Id == idVeredicto && v.HuellaOriginalSha256 != huella, cancellationToken))
        {
            // Un original sustituido sigue siendo del formato de su extensión. Si la cabecera no lo es, no es otro original sino
            // un archivo que no se ha podido leer bien, y se trata como los demás fallos del almacén.
            if (!ValidadorFirmaArchivo.TieneFirmaValidaSiConocida(contenido, archivo.ArchivoUrl!))
                throw new InvalidDataException("El contenido leído no corresponde al formato del archivo.");
            return Result.Fallo<Guid>(VeredictoInboundErrores.OriginalCambiado);
        }
        // Lo devuelto no se copia: basta con haber comprobado que quien decide vio este archivo.
        if (request.Devolucion is not null)
        {
            // La escritura puede cerrarse después de abrir la ficha. Esperar al rollback de la transacción
            // y traducir solo el rechazo de este disparador. Ningún otro fallo de guardado se oculta.
            try
            {
                return await GuardarConOriginalVigenteAsync(null, archivo.ArchivoUrl);
            }
            catch (DbUpdateException error) when (
                error.InnerException is System.Data.Common.DbException { SqlState: "23514" } guarda &&
                guarda.Data[VeredictoInboundErrores.ClaveRestriccion] is "TR_EvidenciasInbound_04")
            {
                descarteCambios.DescartarCambiosPendientes();
                return Result.Fallo<Guid>(EvidenciaInboundErrores.DevolucionCerrada);
            }
        }

        string copia;
        using (var flujo = new MemoryStream(contenido, writable: false))
            copia = await almacen.GuardarAsync(flujo, Path.GetFileName(archivo.ArchivoUrl!), cancellationToken);

        try
        {
            return await GuardarConOriginalVigenteAsync(new EvidenciaInbound.ArchivoCopiado(copia, huella), archivo.ArchivoUrl);
        }
        // El disparador compara la generación al materializar bajo el bloqueo del Trabajador.
        // Tras el rollback también se descarta la evidencia rastreada. Solo un cambio confirmado
        // cierra el veredicto. Si se perdió la lectura se reintentará. El finally retira la copia.
        catch (DbUpdateException error) when (!conservarCopia && request.VeredictoId is not null &&
            error.InnerException is System.Data.Common.DbException { SqlState: "23514" } guarda &&
            guarda.Data[VeredictoInboundErrores.ClaveRestriccion] is string restriccion &&
            restriccion is "TR_VeredictosInbound_IdentidadCambiada" or "TR_VeredictosInbound_LecturaInterrumpida")
        {
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo<Guid>(restriccion == "TR_VeredictosInbound_IdentidadCambiada"
                ? VeredictoInboundErrores.NoAplicable : EvidenciaInboundErrores.NoEncontrada);
        }
        catch (Exception error) when (conservarCopia)
        {
            logger.LogWarning(error, "Se conserva la copia {Copia} de la evidencia Inbound porque la confirmación pudo aplicarse.", copia);
            throw;
        }
        finally
        {
            if (!conservarCopia)
                await BorrarCopiaSinEvidenciaAsync(copia);
        }

        // Un veredicto dado antes de la baja del Centro se aplica igual; un registro firme sería una decisión nueva.
        async Task<bool> AdmiteEsteRegistroAsync(CancellationToken ct) =>
            request.VeredictoId is not null || await RecepcionDelCentro.AbiertaAsync(request.ContratoAccesoId, contratosContext, ct);

        // Solo se distingue para quien aplica un veredicto previo, que ya leyó su contrato: puede volver, así que no lo descarta,
        // pero permite cerrarlo a mano (CerrarVeredictoInboundCommand).
        Error SinAutorizacion() => request.VeredictoId is null
            ? EvidenciaInboundErrores.NoEncontrada : VeredictoInboundErrores.AutorizacionNoVigente;

        Task<Result<Guid>> GuardarConOriginalVigenteAsync(
            EvidenciaInbound.ArchivoCopiado? archivoCopiado, string? referenciaArchivoAutorizado) =>
            serializacionFechas.EjecutarAsync<Result<Guid>>(request.ContratoAccesoId, request.DocumentoOrigenId, referenciaArchivoAutorizado,
                async ct => await LecturaInboundAutoridad.PuedeLeerAsync(request.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, ct)
                        && await AdmiteEsteRegistroAsync(ct)
                    ? null : Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada),
                async (listado, bloqueado, ct) =>
                {
                    if (listado is null || bloqueado is null)
                        return Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);
                    if (listado.AmbitoOriginal != original.AmbitoOriginal
                        || !await TiposPedidosInbound.AdmiteDecisionAsync(contratosContext, plantillasContext, tiposContext,
                            request.ContratoAccesoId, listado, request.TipoDocumentoId, DiaDeNegocio.Hoy(reloj), ct, request.VeredictoId.HasValue))
                        return Result.Fallo<Guid>(EvidenciaInboundErrores.TipoNoEncontrado);
                    var vigente = await RegistroDelOriginal.LeerAsync(contratosContext, evidenciasContext, plantillasContext, tiposContext,
                        request.ContratoAccesoId, request.DocumentoOrigenId, ct);
                    if (vigente.ImpideRegistro(listado.SubidoUtc))
                        return Result.Fallo<Guid>(EvidenciaInboundErrores.YaRegistrada);
                    // Con el Documento original bloqueado (FOR UPDATE), el mismo bloqueo que toma RegistrarVeredictoInboundCommand:
                    // ningún veredicto del par puede nacer entre esta comprobación y el COMMIT.
                    if (request.VeredictoId is null
                        && await ErrorDelVeredictoAsync(request, tenantContratista, ct) is { } enVentana)
                        return Result.Fallo<Guid>(enVentana);
                    if (!bloqueado.CoincidenCon(listado)
                        || !request.FechasVistas!.CoincidenCon(bloqueado.FechaEmision, bloqueado.FechaVencimiento)
                        || !bloqueado.ArchivoCoincide)
                        return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));

                    // Al materializar decide la generación del veredicto previo. En el registro firme
                    // deben coincidir el número visto, el de la copia preparada y el actual bajo bloqueo.
                    if (request is { VeredictoId: null, Rechazo: null, Devolucion: null }
                        && !await serializacionFechas.CotejarNumeroVistoAsync(request.IdentidadVista, tenantContratista,
                            request.ContratoAccesoId, original.TrabajadorId, listado, ct, [original]))
                        return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));

                    if (request.Devolucion is not null && await YaSeLeyoNoAptoAsync(tenantContratista, request.DocumentoOrigenId, ct))
                        return Result.Fallo<Guid>(EvidenciaInboundErrores.YaRegistrada);

                    // La materialización relee el veredicto con su fila bloqueada: un Deshacer concurrente o espera al
                    // COMMIT (y el disparador lo rechaza) o ya lo deshizo (y aquí no está en ventana).
                    var veredicto = request.VeredictoId is { } veredictoId
                        ? await veredictos.ObtenerBloqueadoAsync(veredictoId, ct)
                        : null;
                    // Un solo instante para la comprobación, el alta, el rechazo inicial y la materialización: dos lecturas del reloj
                    // podrían quedar invertidas (ajuste del reloj de pared), y el rechazo no admite un instante anterior a la validación.
                    var ahora = reloj.GetUtcNow().UtcDateTime;
                    if (request.VeredictoId is not null)
                    {
                        if (veredicto is null || VeredictoNoAplicable(veredicto, request, tenantContratista) is not null
                            || await SeDecidioAntesDePedirseEspecificoAsync(veredicto, ahora, ct))
                            return Result.Fallo<Guid>(VeredictoInboundErrores.NoAplicable);
                        if (veredicto.HuellaOriginalSha256 != archivoCopiado?.HuellaSha256)
                            return Result.Fallo<Guid>(VeredictoInboundErrores.OriginalCambiado);
                    }

                    // La evidencia es de quien dio el veredicto, aunque la materialice otro Gestor CAE con el contrato en su
                    // cartera (DECISION_LOG 2026-12-12, opción A); quien la materializa queda como actor en la Auditoría.
                    var autor = veredicto?.RegistradoPorUsuarioId ?? usuarioId;
                    var evidencia = request.Devolucion is { } devolucion
                        ? EvidenciaInbound.DevolverCertificado(procedencia, request.TipoDocumentoId, sujeto, bloqueado.FechaEmision,
                            bloqueado.FechaVencimiento, devolucion.Motivo, autor, ahora, listado.SubidoUtc, vigente.Corte)
                        : EvidenciaInbound.Registrar(
                        procedencia, request.TipoDocumentoId, sujeto, bloqueado.FechaEmision, bloqueado.FechaVencimiento,
                        soloConclusion, request.Conclusion, archivoCopiado, autor, ahora,
                        listado.SubidoUtc, vigente.Corte, veredictoPrevio: veredicto);
                    if (veredicto is null && request.Rechazo is { } rechazo)
                        evidencia.Rechazar(rechazo.Causa, rechazo.Motivo, autor, ahora);
                    await repositorio.AgregarAsync(evidencia, ct);
                    await unitOfWork.SaveChangesAsync(ct);
                    return Result.Exito(evidencia.Id);
                }, cancellationToken, () => conservarCopia = true, original.SoloConclusionAptitud);
    }

    // En cualquier contrato y estado: si ese mismo original ya se leyó como «No apto», devolverlo borraría esa lectura.
    private Task<bool> YaSeLeyoNoAptoAsync(Guid tenantContratista, Guid documentoId, CancellationToken ct) =>
        evidenciasContext.EvidenciasInbound
            .Where(e => e.TenantOrigenId == tenantContratista && e.DocumentoOrigenId == documentoId)
            .AnyAsync(ValoradorRequisitoInbound.NoAptoEnConsulta, ct);

    // Sin veredicto: el registro firme no entra en un par con un veredicto en ventana. Con veredicto: tiene que poder
    // materializarse con este Command.
    private async Task<Error?> ErrorDelVeredictoAsync(RegistrarEvidenciaInboundCommand request, Guid tenantContratista, CancellationToken ct)
    {
        if (request.VeredictoId is not { } veredictoId)
            return await veredictosContext.VeredictosInbound.AnyAsync(
                v => v.ContratoAccesoId == request.ContratoAccesoId && v.DocumentoOrigenId == request.DocumentoOrigenId
                    && v.Estado == EstadoVeredictoInbound.EnVentana, ct)
                ? VeredictoInboundErrores.EnVentana
                : null;

        var veredicto = await veredictosContext.VeredictosInbound.FirstOrDefaultAsync(v => v.Id == veredictoId, ct);
        if (veredicto is null)
            return VeredictoInboundErrores.NoAplicable;
        return VeredictoNoAplicable(veredicto, request, tenantContratista)
            ?? (await SeDecidioAntesDePedirseEspecificoAsync(veredicto, reloj.GetUtcNow().UtcDateTime, ct)
                ? VeredictoInboundErrores.NoAplicable : null);
    }

    // CA-16: si entre la decisión y este momento el contrato empezó a pedir un documento específico, quien validó lo hizo cuando se
    // pedía otro. La evidencia lleva la hora de materialización y contaría como posterior: no se registra, y el par vuelve a la
    // cola para decidirlo con lo que se pide ahora. Un rechazo no acredita nada y se registra igual.
    private async Task<bool> SeDecidioAntesDePedirseEspecificoAsync(VeredictoInbound veredicto, DateTime ahora, CancellationToken ct) =>
        veredicto.Tipo == TipoVeredictoInbound.Validado
        && await ValoradorRequisitoInbound.EmpezoAPedirseEspecificoAsync(contratosContext, plantillasContext,
            veredicto.ContratoAccesoId, veredicto.TipoDocumentoId, veredicto.RegistradoEnUtc, ahora, ct);

    // El veredicto está en ventana, su plazo de Deshacer pasó y dice lo mismo que el Command. Puede ser de otro Gestor CAE
    // (DECISION_LOG 2026-12-12, opción A): la cartera y la capacidad de quien materializa las comprueba este mismo Command,
    // y dentro de la ventana nadie lo materializa, tampoco quien lo dio.
    private Error? VeredictoNoAplicable(VeredictoInbound veredicto, RegistrarEvidenciaInboundCommand request, Guid tenantContratista)
    {
        var rechazo = veredicto.Tipo == TipoVeredictoInbound.Rechazado && veredicto.CausaRechazo is { } causa
            ? new RechazoInicialEvidenciaInbound(causa, veredicto.MotivoRechazo ?? string.Empty)
            : null;
        var coincide = veredicto.Estado == EstadoVeredictoInbound.EnVentana
            && veredicto.ContratoAccesoId == request.ContratoAccesoId
            && veredicto.TenantOrigenId == tenantContratista
            && veredicto.DocumentoOrigenId == request.DocumentoOrigenId
            && veredicto.TipoDocumentoId == request.TipoDocumentoId
            && request.Conclusion is null
            && request.FechasVistas.CoincidenCon(veredicto.FechaEmisionVista, veredicto.FechaVencimientoVista)
            && request.Rechazo == rechazo;
        if (!coincide || (rechazo is null && veredicto.FechaEmisionVista > DiaDeNegocio.Hoy(reloj)))
            return VeredictoInboundErrores.NoAplicable;
        return veredicto.PasadaLaVentana(reloj.GetUtcNow().UtcDateTime) ? null : VeredictoInboundErrores.EnPlazo;
    }

    // El Documento de un veredicto previo no está en un listado leído con la autorización vigente antes y después. La base no
    // dice por qué no se lista ni desde cuándo, así que la cuenta empieza en la primera ausencia que se comprueba aquí y se
    // guarda en el veredicto; con PlazoSinOriginal cumplido, y si otro listado sigue sin él, se da por retirado. Antes se responde
    // «no encontrado», que deja el veredicto en ventana. Sin autorización no se anota ni se cierra: puede volver.
    private async Task<bool> OriginalRetiradoAsync(RegistrarEvidenciaInboundCommand request, CancellationToken ct)
    {
        if (request.VeredictoId is not { } veredictoId
            || await lector.AutorizacionDelContratoAsync(request.ContratoAccesoId, ct) is not { VigenteHoy: true }
            || await veredictos.ReleerAsync(veredictoId, ct) is not { Estado: EstadoVeredictoInbound.EnVentana } veredicto)
            return false;

        var ahora = reloj.GetUtcNow().UtcDateTime;
        var confirmada = veredicto.AusenciaConfirmadaDesdeUtc;
        if (confirmada > ahora - PlazoSinOriginal)
            return false;

        // El listado anterior es previo a cualquier marca. La ausencia solo empieza a contar si, ya escrito que se va a
        // confirmar, otro listado con la autorización vigente sigue sin el Documento y nadie ha borrado esa escritura.
        if (confirmada is null)
        {
            veredicto.ProponerOriginalAusente(ahora);
            if (!await AusenciaDelOriginal.GuardarAsync(veredictoId, unitOfWork, descarteCambios, ct))
                return false;
        }

        // Tampoco se cierra con una sola lectura: con el plazo cumplido, la ausencia se comprueba otra vez.
        if ((await lector.DocumentosAutorizadosAsync(request.ContratoAccesoId, ct)).Any(d => d.DocumentoId == request.DocumentoOrigenId))
        {
            await AusenciaDelOriginal.OlvidarAsync(veredictoId, veredictosContext, veredictos, unitOfWork, descarteCambios, ct);
            return false;
        }
        if (await lector.AutorizacionDelContratoAsync(request.ContratoAccesoId, ct) is not { VigenteHoy: true })
            return false;
        if (confirmada is not null)
            return true;

        veredicto.AnotarOriginalAusente(reloj.GetUtcNow().UtcDateTime);
        await AusenciaDelOriginal.GuardarAsync(veredictoId, unitOfWork, descarteCambios, ct);
        return false;
    }

    private async Task BorrarCopiaSinEvidenciaAsync(string copia)
    {
        // Una cancelación no puede dejar un binario huérfano con datos personales del Tenant de la Empresa contratista.
        try
        {
            await almacen.EliminarAsync(copia, CancellationToken.None);
        }
        catch (Exception errorAlEliminar)
        {
            logger.LogError(errorAlEliminar,
                "No se pudo eliminar la copia {Copia} de una evidencia Inbound que no llegó a guardarse: queda huérfana en el almacenamiento del Tenant.",
                copia);
        }
    }
}

public static class EvidenciaInboundErrores
{
    public static readonly Error DevolucionCerrada = Error.Crear(
        "EvidenciaInbound.DevolucionCerrada", "La devolución de certificados está cerrada temporalmente. Vuelve a abrir el documento más tarde.");

    public static readonly Error DevolucionSoloDeCertificado = Error.Crear(
        "EvidenciaInbound.DevolucionSoloDeCertificado", "Solo se devuelve así un certificado de aptitud.");

    public static readonly Error FechasInvertidas = Error.Crear(
        "EvidenciaInbound.FechasInvertidas", "El vencimiento no puede ser anterior a la emisión.");

    public static readonly Error EmisionFutura = Error.Crear(
        "EvidenciaInbound.EmisionFutura", "La fecha de emisión no puede ser futura.");

    public static readonly Error NoEncontrada = Error.Crear(
        "EvidenciaInbound.NoEncontrada", "No encontramos el contrato de acceso, la autorización o el Documento seleccionados.");

    public static readonly Error YaRegistrada = Error.Crear(
        "EvidenciaInbound.YaRegistrada", "Este Documento ya tiene una evidencia registrada para este contrato de acceso.");

    public static readonly Error TipoNoEncontrado = Error.Crear(
        "EvidenciaInbound.TipoNoEncontrado", "No encontramos el tipo de documento seleccionado.");

    public static readonly Error FaltaConclusion = Error.Crear(
        "EvidenciaInbound.FaltaConclusion", "Este tipo de documento lleva la conclusión de aptitud: indícala.");

    public static readonly Error ConclusionSobra = Error.Crear(
        "EvidenciaInbound.ConclusionSobra", "Solo un certificado de aptitud lleva conclusión de aptitud.");

    public static readonly Error SoloConclusionNoAdmitida = Error.Crear(
        "EvidenciaInbound.SoloConclusionNoAdmitida",
        "Un Documento de Empresa no admite un tipo de solo conclusión de aptitud: la conclusión de aptitud es de un Trabajador.");

    public static readonly Error CertificadoSinTipoPropio = Error.Crear(
        "EvidenciaInbound.CertificadoSinTipoPropio",
        "La Empresa contratista lo ha subido como certificado de aptitud, pero el tipo de documento de tu catálogo no está reconocido como tal. No se ha guardado nada: escribe a Soporte TALVEG para que lo revise.");

    public static readonly Error CertificadoSinTipoDeOrigen = Error.Crear(
        "EvidenciaInbound.CertificadoSinTipoDeOrigen",
        $"La Empresa contratista no lo ha subido como certificado de aptitud. Pídele que lo suba con el tipo «{TipoDocumento.NombreCertificadoAptitud}»; si ya lo usa, escribe a Soporte TALVEG.");

    public static readonly Error OriginalNoExaminado = Error.Crear(
        "EvidenciaInbound.OriginalNoExaminado",
        "El certificado no es el que habías descargado al elegir la conclusión, o todavía no lo has descargado entero. Ábrelo en el visor, revísalo y vuelve a elegir la conclusión.");

    public static readonly Error SinDocumentoIdentidad = Error.Crear(
        "EvidenciaInbound.SinDocumentoIdentidad",
        "El Trabajador no tiene documento de identidad (DNI, NIE o pasaporte) y sin él la conclusión de aptitud no se puede registrar. Lo corrige la Empresa contratista en la ficha del Trabajador.");

    public static readonly Error OriginalSinArchivo = Error.Crear(
        "EvidenciaInbound.OriginalSinArchivo", "El Documento original no tiene un archivo disponible.");

    public static readonly Error ValidaLoQueSubio = Error.Crear(
        "EvidenciaInbound.ValidaLoQueSubio",
        "Lo subiste tú: lo valida otra persona, otro Gestor CAE con este contrato en su cartera o el Administrador de esta organización.");

    public static readonly Error ValidarBajoImpersonacionNoDisponible = Error.Crear(
        "EvidenciaInbound.ValidarBajoImpersonacionNoDisponible",
        "Mientras actúas en nombre de otro usuario no se puede validar. Rechazar sigue disponible.");

    public static readonly Error OriginalNoVisibleParaRevalidar = Error.Crear(
        "EvidenciaInbound.OriginalNoVisibleParaRevalidar",
        "El Documento original ya no se puede leer (sustituido, revocado o fuera de la autorización): no se puede volver a validar esta evidencia.");

    public static readonly Error CertificadoNoSeRechaza = Error.Crear(
        "EvidenciaInbound.CertificadoNoSeRechaza", "Un certificado de aptitud ya registrado no se puede rechazar.");

    public static readonly Error EstadoNoAdmite = Error.Crear(
        "EvidenciaInbound.EstadoNoAdmite", "La evidencia no está en un estado que admita este cambio.");
}
