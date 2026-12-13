using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Infrastructure.Inbound.Caducidades;

internal sealed record ResultadoAvisosInternosInbound(int Programados, int Entregados, int Descartados, int Fallidos);

/// <summary>Una pasada en el ámbito firmado de un Tenant TCE. El llamador mantiene el liderazgo y el interruptor.</summary>
internal sealed class EjecutorAvisosInternosInbound(
    IServiceScopeFactory ambitos, TimeProvider reloj, ICanalAvisosInternosInbound canal)
{
    private sealed record Reserva(int Intento, Guid[] Entregas);
    private sealed record Destino(Guid UsuarioId, CanalAvisoInbound Canal);
    private sealed record Candidato(ReglaAvisoTenantInbound Regla, DateOnly? ToleranciaHasta)
    {
        public HashSet<Guid> ClientesEmpresariales { get; } = [];
        public HashSet<Destino> Destinos { get; } = [];
    }

    private enum Resultado { Entregado, Descartado, Fallido, SinReserva }

    public async Task<ResultadoAvisosInternosInbound> EjecutarAsync(Func<bool> habilitado,
        CancellationToken cancellationToken, int limite = 50)
    {
        if (limite is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limite));
        if (AmbitoActorAuditoria.TipoActorActual != TipoActor.Sistema
            || AmbitoTenantExplicito.TenantIdActual is not { } tenantId || tenantId == Guid.Empty)
            throw new InvalidOperationException("La pasada requiere el Actor Sistema y el Tenant TCE explícito.");
        if (!habilitado())
            return new(0, 0, 0, 0);

        using var plazo = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        plazo.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = plazo.Token;
        int programados;
        try
        {
            programados = await EnTransaccionAsync(db => ProgramarAsync(db, tenantId, limite, ct), ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Otra pasada confirmó el avance del grupo. Las reservas siguen siendo independientes.
            programados = 0;
        }
        var ahora = reloj.GetUtcNow();
        IReadOnlyList<Guid> pendientes;
        await using (var lectura = ambitos.CreateAsyncScope())
        {
            var repositorio = new AvisosInboundRepository(lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>());
            pendientes = await repositorio.ListarPendientesAsync(DiaDeNegocio.De(ahora), ahora.UtcDateTime, limite, ct);
        }

        int entregados = 0, descartados = 0, fallidos = 0, intentados = 0;
        foreach (var id in pendientes)
        {
            if (intentados >= limite || !habilitado())
                break;
            Reserva? reserva;
            try
            {
                reserva = await EnTransaccionAsync(db => ReservarAsync(db, id, ct), ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                continue;
            }

            if (reserva is null)
                continue;
            foreach (var entregaId in reserva.Entregas)
            {
                ct.ThrowIfCancellationRequested();
                if (intentados >= limite || !habilitado())
                    break;
                intentados++;
                var resultado = await EntregarAsync(tenantId, id, entregaId, reserva.Intento, habilitado, ct);
                if (resultado == Resultado.SinReserva)
                    break;
                if (resultado == Resultado.Entregado)
                    entregados++;
                else if (resultado == Resultado.Descartado)
                    descartados++;
                else
                    fallidos++;
            }
        }

        return new(programados, entregados, descartados, fallidos);
    }

    // Los reintentos de EF solo abarcan escrituras en la base. Cada intento usa un contexto limpio.
    private async Task<T> EnTransaccionAsync<T>(Func<CaeManagerDbContext, Task<T>> accion, CancellationToken ct)
    {
        await using var raiz = ambitos.CreateAsyncScope();
        var estrategia = raiz.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Database.CreateExecutionStrategy();
        return await estrategia.ExecuteAsync(async token =>
        {
            await using var ambito = ambitos.CreateAsyncScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            await using var transaccion = await db.Database.BeginTransactionAsync(token);
            var resultado = await accion(db);
            await transaccion.CommitAsync(token);
            return resultado;
        }, ct);
    }

    private async Task<int> ProgramarAsync(CaeManagerDbContext db, Guid tenantId, int limite, CancellationToken ct)
    {
        var hoy = DiaDeNegocio.Hoy(reloj);
        var repositorio = new AvisosInboundRepository(db);
        var grupo = await repositorio.ObtenerGrupoInternoAsync(ct);
        if (grupo?.UltimaPasadaCompletada >= hoy || !await LineaVigenteAsync(db, tenantId, ct))
            return 0;
        var reglas = await ReglasAsync(db, hoy, ct);
        if (reglas.Count == 0)
            return 0;
        grupo ??= await repositorio.ObtenerOCrearGrupoInternoAsync(ct);
        var desde = grupo.UltimaPasadaCompletada ?? hoy.AddDays(-1);
        var existentes = (await db.AvisosProgramados.AsNoTracking()
            .Where(a => a.GrupoDestinoId == grupo.Id && a.DiaPrevisto > desde && a.DiaPrevisto <= hoy)
            .Select(a => new ClaveAvisoInbound(a.GrupoDestinoId, a.ReglaId, a.HechoId, a.DiaPrevisto))
            .ToListAsync(ct)).ToHashSet();
        var candidatos = await CandidatosAsync(db, tenantId, hoy, grupo.Id, desde, reglas, null, existentes, limite, ct);
        foreach (var (clave, candidato) in candidatos)
        {
            var aviso = AvisoProgramadoInbound.Programar(grupo.Id, candidato.Regla,
                clave.HechoId, clave.DiaPrevisto, candidato.ToleranciaHasta);
            foreach (var destino in candidato.Destinos)
                aviso.AgregarEntrega(candidato.Regla, destino.UsuarioId, destino.Canal);
            await repositorio.ObtenerOCrearAvisoAsync(aviso, ct);
        }

        // Al agotar la cota, la próxima pasada omite las claves ya duraderas y continúa el mismo intervalo.
        if (candidatos.Count < limite)
        {
            grupo.CompletarPasada(hoy);
            await db.SaveChangesAsync(ct);
        }
        return candidatos.Count;
    }

    private async Task<Reserva?> ReservarAsync(CaeManagerDbContext db, Guid id, CancellationToken ct)
    {
        var aviso = await new AvisosInboundRepository(db).ObtenerAvisoAsync(id, ct);
        if (aviso is null)
            return null;
        var ahora = reloj.GetUtcNow().UtcDateTime;
        if (aviso.Estado == EstadoEntregaAvisoInbound.EnCurso
            && ahora - aviso.ReservadoEnUtc >= AvisoProgramadoInbound.LimiteReserva)
        {
            aviso.LiberarTrasFallo(ahora);
            await db.SaveChangesAsync(ct);
        }
        if (aviso.Estado != EstadoEntregaAvisoInbound.Pendiente)
            return null;
        var entregas = aviso.Entregas.Where(e => e.Estado == EstadoEntregaAvisoInbound.Pendiente)
            .Select(e => e.Id).Order().ToArray();
        if (entregas.Length == 0)
            return null;
        var intento = aviso.Reservar(ahora);
        await db.SaveChangesAsync(ct);
        // Con una cota pequeña, un primer destinatario que siempre falla no debe monopolizar cada reserva.
        var inicio = (intento - 1) % entregas.Length;
        return new(intento, [.. entregas.Skip(inicio), .. entregas.Take(inicio)]);
    }

    private async Task<Resultado> EntregarAsync(Guid tenantId, Guid id, Guid entregaId, int intento,
        Func<bool> habilitado, CancellationToken ct)
    {
        await using var ambito = ambitos.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var repositorio = new AvisosInboundRepository(db);
        var aviso = await db.AvisosProgramados.AsNoTracking().Include(a => a.Entregas.Where(e => e.Id == entregaId))
            .SingleOrDefaultAsync(a => a.Id == id && a.TenantId == tenantId, ct);
        if (aviso is null || !Vigente(aviso, intento, entregaId))
            return Resultado.SinReserva;
        var entrega = aviso.Entregas.Single();
        var hoy = DiaDeNegocio.Hoy(reloj);
        var reglas = await ReglasAsync(db, hoy, ct);
        if (!reglas.TryGetValue(aviso.ReglaId, out var regla) || regla.Revision != aviso.RevisionProgramada)
            return Resultado.SinReserva;

        var clave = new ClaveAvisoInbound(aviso.GrupoDestinoId, aviso.ReglaId, aviso.HechoId, aviso.DiaPrevisto);
        MotivoDescarteAvisoInbound? motivo = null;
        string? correo = null;
        if (!await LineaVigenteAsync(db, tenantId, ct))
            motivo = MotivoDescarteAvisoInbound.CanalNoVigente;
        else
        {
            var candidatos = await CandidatosAsync(db, tenantId, hoy, aviso.GrupoDestinoId, aviso.DiaPrevisto.AddDays(-1),
                reglas, clave, new HashSet<ClaveAvisoInbound>(), 1, ct);
            if (!candidatos.TryGetValue(clave, out var candidato) || candidato.ToleranciaHasta != aviso.ToleranciaHasta)
                motivo = MotivoDescarteAvisoInbound.HechoNoVigente;
            else
                (motivo, correo) = await RevalidarDestinoAsync(db, tenantId, entrega, candidato, ct);
        }

        if (!await LineaVigenteAsync(db, tenantId, ct)
            || (regla.Disparador == DisparadorAvisoInbound.Vencimiento && !await CaducidadesActivasAsync(db, ct)))
            motivo = MotivoDescarteAvisoInbound.CanalNoVigente;
        var corte = reloj.GetUtcNow().UtcDateTime - AvisoProgramadoInbound.LimiteReserva;
        var vigente = await db.AvisosProgramados.AnyAsync(a => a.Id == id && a.Intentos == intento
            && a.Estado == EstadoEntregaAvisoInbound.EnCurso && a.ReservadoEnUtc > corte
            && a.Entregas.Any(e => e.Id == entregaId && e.Estado == EstadoEntregaAvisoInbound.Pendiente)
            && db.ReglasAvisoInbound.Any(r => r.Id == a.ReglaId && r.Activa && !r.Retirada && r.Revision == a.RevisionProgramada), ct);
        if (!vigente || hoy != DiaDeNegocio.Hoy(reloj) || !habilitado())
            return Resultado.SinReserva;

        if (motivo is null)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!await canal.EntregarAsync(entrega.Id, entrega.UsuarioId, entrega.Canal, correo, ct))
                    return Resultado.Fallido;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // El error del canal puede contener la dirección. Solo se contabiliza el fallo.
                return Resultado.Fallido;
            }
        }

        var confirmado = await repositorio.ObtenerAvisoAsync(id, ct);
        if (confirmado is null || !Vigente(confirmado, intento, entregaId))
            return Resultado.SinReserva;
        var ahora = reloj.GetUtcNow().UtcDateTime;
        if (motivo is { } descarte)
            confirmado.DescartarEntrega(entregaId, intento, ahora, descarte);
        else
            confirmado.ConfirmarEntrega(entregaId, intento, ahora);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Resultado.SinReserva;
        }
        return motivo is null ? Resultado.Entregado : Resultado.Descartado;
    }

    private async Task<(MotivoDescarteAvisoInbound? Motivo, string? Correo)> RevalidarDestinoAsync(
        CaeManagerDbContext db, Guid tenantId, EntregaAvisoInbound entrega, Candidato candidato, CancellationToken ct)
    {
        var cuentas = await DirectorioUsuariosTenant.DestinatariosInboundAsync(db, tenantId, reloj.GetUtcNow(), entrega.UsuarioId, ct);
        var cuenta = cuentas.FirstOrDefault(c => c.ClienteEmpresarialId is null
            || candidato.ClientesEmpresariales.Contains(c.ClienteEmpresarialId.Value));
        if (cuenta is null)
            return (MotivoDescarteAvisoInbound.DestinatarioNoVigente, null);
        if (entrega.Canal == CanalAvisoInbound.Correo && candidato.Regla.PorCorreo && !string.IsNullOrWhiteSpace(cuenta.Correo))
            return (null, cuenta.Correo);
        if (entrega.Canal == CanalAvisoInbound.InicioSesion && candidato.Regla.AlIniciarSesion)
            return (null, null);
        return (MotivoDescarteAvisoInbound.CanalNoVigente, null);
    }

    private bool Vigente(AvisoProgramadoInbound aviso, int intento, Guid entregaId) =>
        aviso is { Estado: EstadoEntregaAvisoInbound.EnCurso, ReservadoEnUtc: { } inicio }
        && aviso.Intentos == intento && reloj.GetUtcNow().UtcDateTime - inicio < AvisoProgramadoInbound.LimiteReserva
        && aviso.Entregas.Any(e => e.Id == entregaId && e.Estado == EstadoEntregaAvisoInbound.Pendiente);

    private Task<bool> LineaVigenteAsync(CaeManagerDbContext db, Guid tenantId, CancellationToken ct) =>
        LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync(db, tenantId, reloj.GetUtcNow().UtcDateTime, ct);

    private static Task<Dictionary<Guid, ReglaAvisoTenantInbound>> ReglasAsync(
        CaeManagerDbContext db, DateOnly hoy, CancellationToken ct) =>
        db.ReglasAvisoInbound.AsNoTracking().Include(r => r.Centros)
            .Where(r => r.Activa && !r.Retirada && r.ActivaDesde <= hoy).ToDictionaryAsync(r => r.Id, ct);

    private async Task<Dictionary<ClaveAvisoInbound, Candidato>> CandidatosAsync(
        CaeManagerDbContext db, Guid tenantId, DateOnly hoy, Guid grupoId, DateOnly desde,
        Dictionary<Guid, ReglaAvisoTenantInbound> reglas, ClaveAvisoInbound? buscada,
        IReadOnlySet<ClaveAvisoInbound> existentes, int limite, CancellationToken ct)
    {
        var activas = await CaducidadesActivasAsync(db, ct);
        var motor = reglas.Values.Select(r => r.ParaMotor()).ToArray();
        var centros = await HechosAvisosInbound.CentrosAsync(db, hoy, ct);
        var cuentas = buscada.HasValue ? [] : await DirectorioUsuariosTenant.DestinatariosInboundAsync(
            db, tenantId, reloj.GetUtcNow(), null, ct);
        var candidatos = new Dictionary<ClaveAvisoInbound, Candidato>();
        foreach (var centro in centros)
        {
            if (!motor.Any(r => r.AplicaEl(centro.CentroId, hoy)))
                continue;
            var visibles = cuentas.Where(c => c.ClienteEmpresarialId == null
                || c.ClienteEmpresarialId == centro.ClienteEmpresarialId).ToArray();
            if (!buscada.HasValue && visibles.Length == 0)
                continue;
            var hechos = await HechosAvisosInbound.LeerAsync(db, centro, reloj.GetUtcNow().UtcDateTime, ct);
            foreach (var hecho in hechos)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var aviso in AvisosInternosInbound.Evaluar(hoy, desde, grupoId, motor, hecho, activas))
                {
                    var clave = aviso.Clave;
                    if (existentes.Contains(clave) || (buscada.HasValue && clave != buscada))
                        continue;
                    var regla = reglas[clave.ReglaId];
                    if (!candidatos.TryGetValue(clave, out var candidato))
                    {
                        if (candidatos.Count >= limite)
                            continue;
                        candidato = new(regla, aviso.ToleranciaHasta);
                    }
                    candidato.ClientesEmpresariales.Add(centro.ClienteEmpresarialId);
                    foreach (var cuenta in visibles)
                    {
                        if (regla.PorCorreo && !string.IsNullOrWhiteSpace(cuenta.Correo))
                            candidato.Destinos.Add(new(cuenta.UsuarioId, CanalAvisoInbound.Correo));
                        if (regla.AlIniciarSesion)
                            candidato.Destinos.Add(new(cuenta.UsuarioId, CanalAvisoInbound.InicioSesion));
                    }
                    if (candidato.Destinos.Count > 0 || buscada.HasValue)
                        candidatos[clave] = candidato;
                    if (candidatos.Count == limite && candidatos.Keys.All(k => k.HechoId.HasValue))
                        return candidatos;
                }
            }
        }
        return candidatos;
    }

    private static async Task<bool> CaducidadesActivasAsync(CaeManagerDbContext db, CancellationToken ct) =>
        (await db.ConfiguracionesInboundTenant.AsNoTracking().SingleOrDefaultAsync(ct))
            ?.ModoDe(CadenaInbound.DocumentoCaducado) == ModoCadena.Activa;
}
