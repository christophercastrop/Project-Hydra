namespace CaeManager.Domain.Operaciones;

/// <summary>
/// Qué usuario del operador responde de qué parte del ámbito de una
/// <see cref="AsignacionOperacion"/> — el nivel de persona de la asignación de
/// responsabilidad operativa (ADR-011 § 2.7).
///
/// <b>La cartera de un Gestor CAE es siempre el Tenant entero</b> (ámbito
/// universal; ADR-011 § 2.7, enmienda 2026-09-23 y D-7, 2026-10-02): el reparto
/// por Cliente empresarial (ámbito {relaciónCliente}) está retirado y ningún
/// productor lo escribe ya. <c>Empresa.EjecutivoUsuarioId</c> es solo la
/// referencia del Gestor CAE de un Cliente empresarial y no concede alcance.
/// Sustituye conceptualmente a <c>AsignacionOperadorDelegado</c> de una
/// delegación Comercial (cartera externa, con rol propio), que durante F1
/// sigue viva y escrita en paralelo.
///
/// <b>El ámbito efectivo es la intersección</b> del ámbito de esta cartera con
/// el de su operación — no una validación de subconjunto. La contención entre
/// dimensiones distintas no es decidible sin mirar los datos ("¿el trabajador A
/// está dentro de la relación con Iberojet?" depende de sus participaciones de
/// hoy), y no hace falta que lo sea: intersecar da siempre el resultado
/// correcto y no puede conceder de más.
///
/// <b>Qué es inmutable y qué no</b>: usuario, rol, ámbito y operador no cambian
/// nunca en una cartera; cambiarlos es cerrarla y abrir otra. Lo único mutable,
/// además del estado, es <see cref="EsPrincipal"/> (ADR-011 § 2.7, enmienda
/// 2026-10-08): la marca del Gestor CAE principal —o Coordinador CAE principal—
/// de la Asignación de Operación. La marca <b>no concede nada en datos</b>: una
/// cartera principal y una de apoyo tienen el mismo ámbito efectivo.
/// <see cref="EraPrincipalAlCerrarsePorCascada"/> no es mutable en ese sentido: se
/// escribe una sola vez, con el cierre.
/// </summary>
public class AsignacionCartera : AsignacionResponsabilidad
{
    public Guid AsignacionOperacionId { get; private set; }

    /// <summary>
    /// Guid suelto hacia <c>ApplicationUser</c>: Identity vive en
    /// Infrastructure y Domain no la referencia — mismo patrón que
    /// <c>AsignacionOperadorDelegado.UsuarioId</c>.
    ///
    /// El invariante de que este usuario pertenece a
    /// <c>OperadorTenantId</c> no puede imponerlo el dominio por esa misma
    /// separación de capas: lo garantizan la validación explícita del comando
    /// de alta, un test de integridad dedicado, y el backfill, que comprueba la
    /// pertenencia en vez de confiar (pueden existir filas legadas que ya la
    /// violan).
    /// </summary>
    public Guid UsuarioId { get; private set; }

    /// <summary>
    /// Rol efectivo dentro del workspace. <c>null</c> significa "usar el rol de
    /// Identity del usuario", que es lo correcto en una cartera interna: el
    /// usuario opera en su propio tenant con el rol que ya tiene.
    ///
    /// En una cartera externa es obligatorio y es lo que evita el fallo que
    /// corrigió en su día el rol efectivo: un usuario que es Administrador en
    /// su tenant no puede llevarse ese rol al tenant ajeno que opera. Código en
    /// texto plano, no enum, porque Domain no referencia los roles de Identity;
    /// la validación de que sea un rol conocido vive en el validador del
    /// comando.
    /// </summary>
    public string? Rol { get; private set; }

    public const int LongitudMaximaRol = 50;

    /// <summary>
    /// Roles de cartera que pueden llevar la marca de principal. Texto plano por el mismo
    /// motivo que <see cref="Rol"/> (Domain no referencia los roles de Identity); los repite
    /// el CHECK <c>CK_AsignacionesCartera_PrincipalSoloGestorCaeTenantEntero</c> y un test de
    /// integración los ata a las constantes de Identity. Consulta nunca es principal.
    /// </summary>
    public static readonly IReadOnlyList<string> RolesQuePuedenSerPrincipal = ["GestorCae", "CoordinadorCae"];

    /// <summary>
    /// Marca del Gestor CAE principal (o Coordinador CAE principal) de la Asignación de
    /// Operación: quién responde de ese Tenant ante el Operador CAE. <b>Como máximo una
    /// cartera no cerrada por operación</b> la lleva; lo impone la base de datos con el
    /// índice único parcial <c>IX_AsignacionesCartera_PrincipalPorOperacion</c>, porque el
    /// dominio ve una cartera y no sus hermanas. No es un rol ni amplía el ámbito efectivo.
    ///
    /// Ese índice no es diferible: pasar la marca de una cartera a otra exige apagar la
    /// primera y guardar, y encender la segunda y guardar, dentro de una transacción.
    /// </summary>
    public bool EsPrincipal { get; private set; }

    private AsignacionCartera()
    {
        // Requerido por EF Core.
    }

    private AsignacionCartera(
        AsignacionOperacion operacion,
        Guid usuarioId,
        string? rol,
        AmbitoAsignacion ambito,
        DateTime vigenciaDesde,
        DateTime? vigenciaHasta,
        DateTime ahora,
        Guid? creadoPorUsuarioId)
    {
        ArgumentNullException.ThrowIfNull(operacion);
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("La cartera debe tener un usuario.", nameof(usuarioId));
        if (operacion.Estado == EstadoAsignacion.Cerrada)
            throw new ArgumentException("No se puede colgar una cartera de una operación cerrada.", nameof(operacion));
        // Invariante de D-7 (2026-10-02): la cartera de un Gestor CAE es siempre el Tenant entero. Una
        // cartera NO cerrada nunca se reparte por Cliente empresarial. Lo repite la base de datos con el
        // CHECK CK_AsignacionesCartera_TenantEnteroSalvoCerrada (una cartera por Cliente empresarial
        // solo puede existir ya como historia cerrada, que EF rehidrata sin pasar por este constructor).
        // Lo acotado vive en la Asignación de Operación, no en la cartera.
        if (ambito.RelacionClienteId is not null)
            throw new ArgumentException(
                "La cartera de un Gestor CAE es siempre el Tenant entero: no se reparte por Cliente empresarial " +
                "(D-7). Para acotar el alcance se acota la Asignación de Operación.", nameof(ambito));

        AsignacionOperacionId = operacion.Id;
        // Denormalizados desde la operación, no desde el llamante: la FK
        // compuesta (AsignacionOperacionId, PropietarioTenantId) los ata a la
        // operación en la base de datos, así que copiarlos de otro sitio sería
        // un error que la BD rechazaría.
        PropietarioTenantId = operacion.PropietarioTenantId;
        OperadorTenantId = operacion.OperadorTenantId;
        UsuarioId = usuarioId;
        Rol = string.IsNullOrWhiteSpace(rol) ? null : rol.Trim();
        CreadoPorUsuarioId = creadoPorUsuarioId;
        EstablecerAmbito(ambito);
        EstablecerVigencia(vigenciaDesde, vigenciaHasta, ahora);
    }

    /// <summary>
    /// Enciende la marca de principal. Solo sobre una cartera no cerrada, del Tenant entero, <b>sin
    /// fecha de fin</b> (decisión de Chris del 2026-12-25: quien responde de un Tenant no puede tener
    /// un acceso temporal) y con rol Gestor CAE o Coordinador CAE; sin rol propio solo en una operación interna,
    /// donde vale el de Identity y quien llama responde de que sea uno de esos dos. Que no
    /// haya ya otra principal bajo la misma operación lo comprueba quien llama y lo impone
    /// el índice único. Idempotente.
    /// </summary>
    public void DesignarPrincipal()
    {
        if (Estado == EstadoAsignacion.Cerrada)
            throw new InvalidOperationException("Una cartera cerrada no puede ser la principal.");
        if (!Ambito.EsUniversal)
            throw new InvalidOperationException("Solo una cartera del Tenant entero puede ser la principal.");
        if (VigenciaHasta is not null)
            throw new InvalidOperationException("Una cartera con fecha de fin no puede ser la principal.");
        if (Rol is null ? !EsOperacionInterna : !RolesQuePuedenSerPrincipal.Contains(Rol))
            throw new InvalidOperationException(
                $"Solo una cartera de Gestor CAE o de Coordinador CAE puede ser la principal (rol: {Rol ?? "sin rol"}).");

        EsPrincipal = true;
    }

    /// <summary>Apaga la marca de principal. Idempotente; la cartera sigue viva y con el mismo ámbito efectivo.</summary>
    public void DejarDeSerPrincipal() => EsPrincipal = false;

    /// <summary>
    /// Si esta cartera llevaba la marca de principal en el instante en que la cerró la cascada
    /// de su Asignación de Operación (la delegación se desactivó). Es <b>histórico</b>, no la
    /// marca: una cartera cerrada sigue sin ser la principal de nada y no ocupa el índice
    /// único. Servía para que, al reactivar la delegación, volviera a ser principal quien lo era
    /// (D-9, 2026-10-08); desde la decisión de Chris del 2026-11-14 (opción A en la PR #2223)
    /// reactivar no repone ninguna Asignación de Cartera, y el dato queda como histórico sin lector.
    ///
    /// Solo lo escribe <see cref="CerrarPorCascadaDeLaOperacion"/>. La retirada individual, la
    /// expiración por fecha y cualquier otro cierre lo dejan en <c>false</c>. Lo repite la base de
    /// datos con el CHECK <c>CK_AsignacionesCartera_EraPrincipalSoloCerrada</c>.
    /// </summary>
    public bool EraPrincipalAlCerrarsePorCascada { get; private set; }

    /// <summary>Una cartera cerrada no es la principal de nada: el cierre apaga la marca.</summary>
    public override void Cerrar(MotivoCierreAsignacion motivo, DateTime ahora)
    {
        base.Cerrar(motivo, ahora);
        EsPrincipal = false;
    }

    /// <summary>
    /// El cierre que arrastra la cascada de la Asignación de Operación entera. Cierra igual que
    /// <see cref="Cerrar"/> —la marca se apaga— y además recuerda si la llevaba
    /// (<see cref="EraPrincipalAlCerrarsePorCascada"/>).
    /// </summary>
    public void CerrarPorCascadaDeLaOperacion(MotivoCierreAsignacion motivo, DateTime ahora)
    {
        var eraPrincipal = EsPrincipal;
        Cerrar(motivo, ahora);
        EraPrincipalAlCerrarsePorCascada = eraPrincipal;
    }

    /// <summary>
    /// Guarda de la emisión <b>automática</b> de una cartera desde una fila heredada
    /// (<see cref="AsignacionOperadorDelegado"/>), la del arranque: solo se emite a quien nunca tuvo
    /// ninguna Asignación de Cartera bajo una Asignación de Operación Outbound externa del par
    /// (Tenant propietario, Operador CAE externo), es decir, al traslado inicial del modelo antiguo.
    /// Cualquier histórico la bloquea: una cartera cerrada por una revocación, por la caducidad o
    /// por una reconciliación, una Programada o Suspendida, viva o cerrada, y también una cerrada
    /// antes de que se guardara su estado. Lo que fue no vuelve solo (decisión de Chris del
    /// 2026-11-14: reactivar no repone carteras, la fila heredada tras la expiración falla cerrada y
    /// una Programada cerrada por una revocación bloquea también Consulta). No hace falta saber en
    /// qué estado se cerró: en duda, falla cerrada.
    /// </summary>
    public static bool FilaHeredadaPuedeEmitir(IEnumerable<AsignacionCartera> carterasDeLaPersonaEnElPar)
    {
        ArgumentNullException.ThrowIfNull(carterasDeLaPersonaEnElPar);
        return !carterasDeLaPersonaEnElPar.Any();
    }

    /// <summary>
    /// Guarda de la emisión por un <b>acto explícito</b> (el alta de la persona como operador
    /// delegado): no se emite una cartera Vigente junto a una viva de la persona en el par que hoy no
    /// autoriza —Suspendida o Programada, o Vigente bajo una operación que no está Vigente—, porque la
    /// nueva saltaría la suspensión o el calendario de aquella. Reanudarla es otro acto. Las cerradas
    /// no cuentan: el acto explícito es precisamente quien decide volver a conceder.
    /// </summary>
    public static bool HayAlgunaVivaQueNoAutoriza(
        IEnumerable<(AsignacionCartera Cartera, AsignacionOperacion Operacion)> carterasDeLaPersonaEnElPar)
    {
        ArgumentNullException.ThrowIfNull(carterasDeLaPersonaEnElPar);
        return carterasDeLaPersonaEnElPar.Any(x =>
        {
            if (x.Operacion.Id != x.Cartera.AsignacionOperacionId)
                throw new ArgumentException("La operación no es la de la cartera.", nameof(carterasDeLaPersonaEnElPar));
            return x.Cartera.Estado != EstadoAsignacion.Cerrada
                   && (x.Cartera.Estado != EstadoAsignacion.Vigente || x.Operacion.Estado != EstadoAsignacion.Vigente);
        });
    }

    /// <summary>
    /// Cartera de un usuario del propio tenant sobre una operación interna
    /// (normalmente la raíz). Sin rol propio: vale el de Identity.
    /// </summary>
    /// <param name="rol">
    /// Normalmente <c>null</c>: en su propio tenant el usuario opera con el rol
    /// que ya tiene. Se admite un rol explícito para el caso de migración en el
    /// que la fila de origen lo traía fijado y perderlo cambiaría lo que ese
    /// usuario puede hacer.
    /// </param>
    public static AsignacionCartera Interna(
        AsignacionOperacion operacion,
        Guid usuarioId,
        AmbitoAsignacion ambito,
        DateTime vigenciaDesde,
        DateTime? vigenciaHasta,
        DateTime ahora,
        Guid? creadoPorUsuarioId = null,
        string? rol = null)
    {
        if (!operacion.EsOperacionInterna)
            throw new ArgumentException(
                "Una cartera interna exige una operación interna.", nameof(operacion));

        return new AsignacionCartera(
            operacion, usuarioId, rol, ambito, vigenciaDesde, vigenciaHasta, ahora, creadoPorUsuarioId);
    }

    /// <summary>
    /// Cartera de un usuario del tenant operador sobre una operación externa.
    /// El rol es obligatorio y acota lo que ese usuario puede hacer dentro del
    /// workspace delegado, con independencia de su rol en su propio tenant.
    /// </summary>
    public static AsignacionCartera Externa(
        AsignacionOperacion operacion,
        Guid usuarioId,
        string rol,
        AmbitoAsignacion ambito,
        DateTime vigenciaDesde,
        DateTime? vigenciaHasta,
        DateTime ahora,
        Guid? creadoPorUsuarioId = null)
    {
        if (operacion.EsOperacionInterna)
            throw new ArgumentException(
                "Una cartera externa exige una operación externa.", nameof(operacion));
        if (string.IsNullOrWhiteSpace(rol))
            throw new ArgumentException("Una cartera externa debe fijar un rol efectivo.", nameof(rol));

        return new AsignacionCartera(
            operacion, usuarioId, rol, ambito, vigenciaDesde, vigenciaHasta, ahora, creadoPorUsuarioId);
    }
}
