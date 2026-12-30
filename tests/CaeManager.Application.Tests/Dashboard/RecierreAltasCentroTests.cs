using System.Text.Json;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Facturacion;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Dashboard;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

public partial class RecierreAltasCentroTests
{
    [Theory]
    [InlineData(10, 0, 1)]
    [InlineData(2, 1, 0)]
    [InlineData(20, 1, 0)]
    public async Task La_duda_smtp_solo_adelanta_el_cobro_si_el_Centro_estaba_de_alta(
        int diaReclamacion, int unidadesEnero, int unidadesFebrero)
    {
        var historia = new Historia();
        var enero = Inicio(1);
        var febrero = Inicio(2);
        var centro = historia.Crear(1, enero.AddDays(1), ViaAltaCentro.Outbound);
        var propioInbound = historia.Crear(2, enero.AddDays(1), ViaAltaCentro.PropioInbound);
        var sedes = new[] { centro, propioInbound };
        foreach (var sede in sedes)
        {
            historia.Eliminar(sede, enero.AddDays(2));
            historia.Restaurar(sede, enero.AddDays(19));
            historia.Eliminar(sede, enero.AddDays(20));
        }
        historia.ReclamarPorSmtp(enero.AddDays(diaReclamacion - 1).AddHours(12));
        await historia.CerrarAsync(1);
        foreach (var sede in sedes)
        {
            historia.Restaurar(sede, febrero);
            historia.Usar(sede, febrero.AddDays(1));
        }
        await historia.CerrarAsync(2);
        Comprobar();

        historia.Reabrir(1);
        await historia.CerrarAsync(1);
        historia.Reabrir(2);
        await historia.CerrarAsync(2);
        Comprobar();

        void Comprobar()
        {
            var alta = historia.Altas(1).Single();
            alta.CentroId.Should().Be(centro);
            alta.AltaUtc.Should().Be(enero.AddDays(1));
            alta.Motivo.Should().Be(unidadesEnero == 0 ? MotivoAltaCentro.SinActividad : MotivoAltaCentro.ActividadDesconocida);
            var altas = historia.Altas(1).Concat(historia.Altas(2)).ToList();
            altas.Should().NotContain(a => a.CentroId == propioInbound,
                "la vía propia Inbound queda fuera del honorario en cada intervalo y al recerrar");
            // Cambio de Operador CAE externo al empezar febrero.
            int Unidades(TramoDeVigencia tramo) => ValoracionOperadorCae.EnTramos(altas, [tramo])!.Count(a => a.Cobrable);
            Unidades(new(enero, febrero)).Should().Be(unidadesEnero);
            Unidades(new(febrero, Inicio(3))).Should().Be(unidadesFebrero);
        }
    }

    [Fact]
    public async Task Recerrar_febrero_tras_purgar_la_auditoria_conserva_la_restauracion_cobrada()
    {
        var historia = new Historia();
        var centro = historia.Crear(1, Inicio(1), ViaAltaCentro.Outbound);
        historia.Eliminar(centro, Inicio(1).AddDays(1));
        await historia.CerrarAsync(1);
        var restauracion = Inicio(2).AddDays(4);
        historia.Restaurar(centro, restauracion);
        historia.Usar(centro, restauracion.AddDays(1));
        await historia.CerrarAsync(2);
        Comprobar();

        historia.PurgarAntesDe(Inicio(3));
        historia.Reabrir(2);
        await historia.CerrarAsync(2);
        Comprobar();
        historia.Altas(2).Single().Motivo.Should().Be(MotivoAltaCentro.ActividadDesconocida);

        void Comprobar()
        {
            historia.Altas(1).Single().Cobrable.Should().BeFalse();
            var cobro = historia.Altas(2).Single();
            cobro.Cobrable.Should().BeTrue();
            cobro.CentroId.Should().Be(centro);
            cobro.AltaUtc.Should().Be(restauracion);
        }
    }

    [Theory]
    [InlineData(false, false, null, false, 0)]
    [InlineData(true, false, null, false, 1)]
    [InlineData(true, true, null, false, 1)]
    // Sin la cabecera se desconoce el Cliente empresarial, incluso con enlace en enero.
    [InlineData(true, false, 1, false, 1)]
    [InlineData(true, false, 2, false, 1)]
    [InlineData(true, false, null, true, 0)]
    public async Task La_entrega_smtp_del_Tenant_propietario_sin_destino_conocido_deja_duda(
        bool entregado, bool enCopia, int? mesEnlace, bool otroTenant, int unidades)
    {
        var historia = new Historia();
        var centro = historia.Crear(1, Inicio(1), ViaAltaCentro.Outbound);
        historia.EnvioSmtp(Inicio(1).AddHours(1), entregado, enCopia, mesEnlace, otroTenant);
        historia.Eliminar(centro, Inicio(1).AddDays(1));
        await historia.CerrarAsync(1);
        Comprobar();
        historia.Reabrir(1);
        await historia.CerrarAsync(1);
        Comprobar();

        void Comprobar()
        {
            var altas = historia.Altas(1);
            altas.Count(a => a.Cobrable).Should().Be(unidades);
            altas.Single().Motivo.Should().Be(unidades == 1 ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.SinActividad);
        }
    }

    [Fact]
    public Task Recerrar_la_creacion_exenta_conserva_el_cobro_de_febrero() =>
        RecerrarExencionAsync(2);

    [Fact]
    public Task Recerrar_la_restauracion_exenta_conserva_el_cobro_de_marzo() =>
        RecerrarExencionAsync(3);

    private static async Task RecerrarExencionAsync(int mesDeCobro)
    {
        var historia = new Historia();
        var centro = historia.Crear(1, Inicio(1), ViaAltaCentro.Outbound);
        historia.Eliminar(centro, Inicio(1).AddDays(1));
        await historia.CerrarAsync(1);
        for (var mes = 2; mes <= mesDeCobro; mes++)
        {
            historia.Restaurar(centro, Inicio(mes));
            if (mes < mesDeCobro)
                historia.Eliminar(centro, Inicio(mes).AddDays(1));
            else
                historia.Usar(centro, Inicio(mes).AddDays(1));
            await historia.CerrarAsync(mes);
        }

        var exento = mesDeCobro - 1;
        var original = historia.Altas(exento).Single();
        original.Cobrable.Should().BeFalse();
        original.AltaUtc.Should().Be(Inicio(exento));
        var cobrada = historia.Altas(mesDeCobro).Single();
        cobrada.Cobrable.Should().BeTrue();

        historia.Reabrir(exento);
        await historia.CerrarAsync(exento);
        historia.Reabrir(mesDeCobro);
        await historia.CerrarAsync(mesDeCobro);

        historia.Altas(mesDeCobro).Should().Equal(cobrada);
        historia.Altas(exento).Should().Equal(original);
    }

    [Theory]
    [InlineData(194)]
    [InlineData(161)]
    [InlineData(162)]
    [InlineData(20271231)]
    public Task Cada_Centro_paga_una_sola_alta_si_procede_y_el_recierre_sin_cambios_conserva_la_foto(int semilla) =>
        ComprobarHistoriaAsync(semilla, conReclamaciones: false);

    [Theory]
    [InlineData(194)]
    [InlineData(161)]
    [InlineData(162)]
    [InlineData(20271231)]
    public Task Las_bajas_intermedias_y_el_cambio_de_Operador_CAE_externo_respetan_la_primera_alta_del_mes(int semilla) =>
        ComprobarHistoriaAsync(semilla, conReclamaciones: true);

    private static async Task ComprobarHistoriaAsync(int semilla, bool conReclamaciones)
    {
        var azar = new Random(semilla);
        var historia = new Historia();
        var propioInbound = historia.Crear(-1, Inicio(1), ViaAltaCentro.PropioInbound);
        historia.Usar(propioInbound, Inicio(1).AddDays(1));
        var meses = Enumerable.Range(1, 8).ToArray();
        var esperado = new Dictionary<Guid, (int Mes, DateTime Alta)>();
        var altas = Enumerable.Range(1, 40).ToLookup(_ => azar.Next(1, 5));
        var centros = new Dictionary<int, Guid>();
        var pendientes = new List<int>();
        var originales = new Dictionary<int, string>();
        foreach (var mes in meses)
        {
            // Una reclamación del Cliente empresarial entre el primer paso y el segundo.
            if (conReclamaciones)
                historia.ReclamarPorSmtp(Inicio(mes).AddHours(36));
            foreach (var numero in altas[mes])
                centros.Add(numero, historia.Crear(numero, Inicio(mes), numero % 2 == 0 ? ViaAltaCentro.Outbound : null));
            foreach (var (n, centro) in centros)
            {
                var vivo = historia.Vivo(centro);
                var vivoAlReclamar = vivo;
                DateTime? primeraAlta = vivo ? Inicio(mes) : null;
                var pasos = azar.Next(8);
                for (var paso = 1; paso <= pasos; paso++)
                {
                    var fecha = Inicio(mes).AddDays(paso);
                    if (!vivo)
                    {
                        historia.Restaurar(centro, fecha);
                        primeraAlta ??= fecha;
                        vivo = true;
                    }
                    else if (n % 4 != 0 && azar.Next(3) == 0)
                    {
                        historia.Usar(centro, fecha);
                        esperado.TryAdd(centro, (mes, primeraAlta!.Value));
                    }
                    else
                    {
                        historia.Eliminar(centro, fecha);
                        vivo = false;
                        // Una Visita registrada durante la baja tampoco puede adelantar el cobro.
                        if (conReclamaciones)
                            historia.Usar(centro, fecha.AddHours(3));
                    }
                    if (paso == 1) vivoAlReclamar = vivo;
                }

                // Un Centro de Trabajo aún de alta al acabar el mes devenga el alta ordinaria.
                // Reservar también historias completas con bajas sin uso en todos los meses.
                if (vivo && n % 4 == 0)
                {
                    historia.Eliminar(centro, Inicio(mes).AddDays(10));
                    vivo = false;
                }
                if (vivo || (conReclamaciones && vivoAlReclamar))
                    esperado.TryAdd(centro, (mes, primeraAlta!.Value));
            }

            // Alternar cierres con nuevas bajas y restauraciones en meses posteriores.
            pendientes.Add(mes);
            if (azar.Next(2) == 0)
            {
                var pendiente = pendientes[azar.Next(pendientes.Count)];
                await historia.CerrarAsync(pendiente);
                originales.Add(pendiente, historia.Foto(pendiente));
                pendientes.Remove(pendiente);
            }
        }

        foreach (var mes in pendientes.OrderBy(_ => azar.Next()))
        {
            await historia.CerrarAsync(mes);
            originales.Add(mes, historia.Foto(mes));
        }
        ComprobarCobros();

        // Puede haber varios meses reabiertos a la vez. El orden de recierre es independiente.
        for (var ronda = 0; ronda < 5; ronda++)
        {
            azar.Shuffle(meses);
            var abiertos = meses.Take(ronda == 0 ? meses.Length : azar.Next(1, meses.Length + 1)).ToArray();
            foreach (var mes in abiertos)
                historia.Reabrir(mes);
            azar.Shuffle(abiertos);
            foreach (var mes in abiertos)
            {
                await historia.CerrarAsync(mes);
                historia.Foto(mes).Should().Be(originales[mes], "semilla {0}, ronda {1}, mes {2}", semilla, ronda, mes);
            }
            ComprobarCobros();
        }

        void ComprobarCobros()
        {
            meses.SelectMany(historia.Altas).Should().NotContain(a => a.CentroId == propioInbound,
                "un Centro propio Inbound queda fuera de la liquidación incluso con actividad");
            var cobros = meses.SelectMany(m => historia.Altas(m).Where(a => a.Cobrable)
                .Select(a => (Centro: a.CentroId, Mes: m, Alta: a.AltaUtc)));
            cobros.OrderBy(c => c.Centro).Should().Equal(
                esperado.OrderBy(p => p.Key).Select(p => (Centro: (Guid?)p.Key, p.Value.Mes, p.Value.Alta)), "semilla {0}", semilla);

            // El Operador CAE externo cambia a mitad del primer día de marzo, antes de las restauraciones.
            var cambio = Inicio(3).AddHours(12);
            var facturables = meses.SelectMany(historia.Altas).Where(a => a.Cobrable).ToList();
            foreach (var tramo in new[] { new TramoDeVigencia(Inicio(1), cambio), new TramoDeVigencia(cambio, Inicio(9)) })
            {
                var asignadas = ValoracionOperadorCae.EnTramos(facturables, [tramo])!;
                asignadas.Select(a => a.CentroId).Order().Should().Equal(esperado
                    .Where(p => p.Value.Alta >= tramo.DesdeUtc && p.Value.Alta < tramo.HastaUtc)
                    .Select(p => (Guid?)p.Key).Order(), "semilla {0}, tramo {1}", semilla, tramo);
            }
        }
    }

    private static DateTime Inicio(int mes) => new MesCuadroDireccion(2027, mes).InicioUtc;

    // Solo se sustituyen los almacenes. La lectura de auditoría e historial, las decisiones,
    // la foto JSON y el ciclo de vida del cierre son los de producción.
    private sealed partial class Historia : IAuditoriaQueryContext, ICierresCuadroDireccion, ITenantActual
    {
        private readonly List<RegistroAuditoria> registros = [];
        private readonly Dictionary<Guid, CentroMedido> centros = [];
        private readonly Dictionary<int, CierreMensualTenantBeneficiario> cierres = [];
        private static readonly Guid Tenant = new(1, 1, 0, new byte[8]);
        private static readonly Guid ClienteEmpresarial = new(2, 1, 0, new byte[8]);
        private DateTime ahora = Inicio(9);

        public Guid? TenantId => Tenant;
        public IQueryable<RegistroAuditoria> RegistrosAuditoria => new TestAsyncQueryable<RegistroAuditoria>(registros.AsQueryable());
        public IQueryable<RegistroAccesoDocumentoSensible> RegistrosAccesoDocumentoSensible => throw new NotSupportedException();
        public IQueryable<CierreMensualTenantBeneficiario> CierresMensuales =>
            new TestAsyncQueryable<CierreMensualTenantBeneficiario>(cierres.Values.AsQueryable());

        public void Agregar(CierreMensualTenantBeneficiario cierre)
        {
            Sellar(cierre);
            cierres.Add(cierre.Mes, cierre);
        }

        private static void Sellar(EntidadConTenant entidad) =>
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, Tenant);

        private void Registrar(string tipo, Guid id, DateTime fecha, object datos, bool cambio = false, bool aceptado = false)
        {
            var accion = aceptado ? RegistroAuditoria.AccionSalidaAceptada
                : tipo == "Mensaje" ? RegistroAuditoria.AccionExportacion : cambio ? "Modificado" : "Creado";
            Guid? autor = tipo is "Mensaje" or "SolicitudPrioridadDocumento" ? usuario : null;
            var registro = new RegistroAuditoria(tipo, id, accion, cambio ? "{}" : null,
                JsonSerializer.Serialize(datos), autor, autor.HasValue ? TipoActorAuditoria.Persona : TipoActorAuditoria.Sistema,
                actorRealUsuarioId: autor);
            Sellar(registro);
            typeof(RegistroAuditoria).GetProperty(nameof(RegistroAuditoria.FechaUtc))!.SetValue(registro, fecha);
            registros.Add(registro);
        }

        public Guid Crear(int numero, DateTime fecha, ViaAltaCentro? viaAlta)
        {
            var id = new Guid(numero, 0, 0, new byte[8]);
            centros.Add(id, new CentroMedido(id, ClienteEmpresarial, "Norte", new VidaDeRegistro { CreadoEnUtc = fecha }, viaAlta));
            Registrar("Centro", id, fecha, new { CreadoEnUtc = fecha });
            return id;
        }

        public bool Vivo(Guid id) => !centros[id].Vida.EstaEliminado;
        public void Eliminar(Guid id, DateTime fecha) => Cambiar(id, fecha, fecha);
        public void Restaurar(Guid id, DateTime fecha) => Cambiar(id, fecha, null);
        public void Usar(Guid id, DateTime fecha) =>
            Registrar("Visita", new Guid(registros.Count, 2, 0, new byte[8]), fecha, new { CentroId = id });
        public void ReclamarPorSmtp(DateTime fecha) =>
            Registrar("ReclamacionDocumental", new Guid(registros.Count, 3, 0, new byte[8]), fecha, new { ClienteId = ClienteEmpresarial });

        public void PurgarAntesDe(DateTime fecha) => registros.RemoveAll(r => r.FechaUtc < fecha);

        public void EnvioSmtp(DateTime fecha, bool entregado, bool enCopia, int? mesEnlace, bool otroTenant,
            Guid? clienteEmpresarialId = null)
        {
            var id = Guid.NewGuid();
            var otro = Guid.NewGuid();
            void Anotar(DateTime instante, object datos)
            {
                Registrar("EnvioReclamacion", id, instante, datos, cambio: instante != fecha);
                if (otroTenant)
                    typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(registros[^1], otro);
            }

            Anotar(fecha, new
            {
                _entregados = Array.Empty<string>(),
                _entregadosEnCopia = Array.Empty<string>(),
                ReclamacionDocumentalId = (Guid?)null,
            });
            if (entregado)
            {
                var destinos = new[] { "prueba@example.invalid" };
                Anotar(fecha.AddMinutes(1), enCopia ? new { _entregadosEnCopia = destinos } : new { _entregados = destinos });
            }
            if (mesEnlace is { } mes)
            {
                var reclamacion = Guid.NewGuid();
                var enlace = Inicio(mes).AddHours(2);
                Anotar(enlace, new { ReclamacionDocumentalId = reclamacion });
                if (clienteEmpresarialId.HasValue)
                    Registrar("ReclamacionDocumental", reclamacion, enlace, new { ClienteId = clienteEmpresarialId });
            }
        }

        private void Cambiar(Guid id, DateTime fecha, DateTime? baja)
        {
            var vida = new VidaDeRegistro
            {
                CreadoEnUtc = centros[id].Vida.CreadoEnUtc,
                EstaEliminado = baja.HasValue,
                EliminadoEnUtc = baja,
            };
            centros[id] = centros[id] with { Vida = vida };
            Registrar("Centro", id, fecha, new { vida.EstaEliminado, vida.EliminadoEnUtc }, cambio: true);
        }

        public string Foto(int mes) => cierres[mes].FotoJson;
        public IReadOnlyList<AltaCentroDelMes> Altas(int mes) => FotoCierreMensual.Leer(Foto(mes)).AltasParaCobro!;
        public void Reabrir(int mes)
        {
            ahora = ahora.AddDays(1);
            cierres[mes].Reabrir("Revisar el alta", ahora);
        }

        public async Task CerrarAsync(int numero)
        {
            var mes = new MesCuadroDireccion(2027, numero);
            var actividad = await AltasDeCentro.LeerActividadAsync(this, Tenant, centros.Values,
                mes.InicioUtc, mes.FinUtc, new HistorialAltasCentro(this, this), default);
            var altas = AltasDeCentro.Resolver(new MesAMedir(mes, mes.FinUtc), centros.Values, actividad);
            var medida = new MedicionCuadroDireccion(0, 0, 0, 0, 0, 0, 0, [], new(0, 0, 0, 0, 0, 0, 0, 0));
            var foto = new FotoCierreMensual(medida, []) { AltasParaCobro = altas }.Serializar();
            ahora = ahora.AddMonths(1);
            if (cierres.TryGetValue(numero, out var cierre))
                cierre.Recerrar(foto, ahora);
            else
                Agregar(CierreMensualTenantBeneficiario.Crear(2027, numero, foto, false, ahora));
        }
    }
}
