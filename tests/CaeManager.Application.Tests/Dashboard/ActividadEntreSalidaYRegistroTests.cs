using System.Text.Json;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

public partial class ActividadEntreSalidaYRegistroTests
{
    private static readonly MesCuadroDireccion Enero = new(2027, 1);
    private static readonly Guid ClienteEmpresarial = Guid.NewGuid();
    internal static readonly Guid Centro = Guid.NewGuid();
    private static readonly Guid PropioInbound = Guid.NewGuid();
    private static readonly Guid OtroCentro = Guid.NewGuid();
    private static readonly Guid OtroClienteEmpresarial = Guid.NewGuid();

    [Theory]
    [InlineData("SMTP", false)]
    [InlineData("SMTP", true)]
    [InlineData("Buzón", false)]
    [InlineData("Buzón", true)]
    [InlineData("Buzón previo", false)]
    [InlineData("Buzón previo", true)]
    [InlineData("Sin apunte", false)]
    [InlineData("Sin apunte", true)]
    public async Task Baja_entre_salida_y_registro_y_despues_de_ambos(string via, bool conCentro)
    {
        var salida = Enero.InicioUtc.AddDays(5);
        var registro = salida.AddHours(2);
        foreach (var baja in new[] { salida.AddMinutes(-1), registro.AddMinutes(1), salida.AddMinutes(1), salida, registro })
        {
            var historia = new Historia();
            historia.Enviar(via, salida, registro, conCentro ? Centro : null, ClienteEmpresarial);
            var altas = await historia.MedirAsync(baja);
            var esperado = baja < salida ? MotivoAltaCentro.SinActividad
                : conCentro && baja >= registro ? MotivoAltaCentro.ConActividad : MotivoAltaCentro.ActividadDesconocida;
            altas[Centro].Should().Be(esperado, "la baja fue a {0:O}", baja);
            altas.Should().NotContainKey(PropioInbound);
            altas[OtroCentro].Should().Be(MotivoAltaCentro.SinActividad);
            altas[historia.Vecino].Should().Be(conCentro || baja < salida
                ? MotivoAltaCentro.SinActividad : MotivoAltaCentro.ActividadDesconocida);
        }
    }

    [Theory]
    [InlineData("Prioridad")]
    [InlineData("Buzón")]
    [InlineData("SMTP")]
    public async Task La_salida_para_un_Centro_propio_Inbound_no_devenga_honorario_ni_afecta_a_los_de_Outbound(string via)
    {
        var historia = new Historia();
        var salida = Enero.FinUtc.AddMinutes(-2);
        historia.Enviar(via, salida, Enero.FinUtc.AddMinutes(1), PropioInbound, ClienteEmpresarial);

        var altas = await historia.MedirAsync(salida);

        altas.Should().NotContainKey(PropioInbound);
        altas[Centro].Should().Be(MotivoAltaCentro.SinActividad);
        altas[historia.Vecino].Should().Be(MotivoAltaCentro.SinActividad);
        altas[OtroCentro].Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData("SMTP")]
    [InlineData("Buzón")]
    [InlineData("Buzón previo")]
    [InlineData("Prioridad")]
    public async Task Registro_en_febrero_solo_afecta_al_destino_de_enero(string via)
    {
        var historia = new Historia();
        var salida = Enero.FinUtc.AddMinutes(-2);
        var registro = via == "Prioridad" ? Enero.FinUtc.AddSeconds(1) : salida.AddHours(24);
        historia.Enviar(via, salida, registro, via == "Prioridad" ? Centro : null, ClienteEmpresarial);
        var altas = await historia.MedirAsync(salida.AddMinutes(1));
        altas[Centro].Should().Be(MotivoAltaCentro.ActividadDesconocida);
        altas[OtroCentro].Should().Be(MotivoAltaCentro.SinActividad);
        altas[historia.Vecino].Should().Be(via == "Prioridad"
            ? MotivoAltaCentro.SinActividad : MotivoAltaCentro.ActividadDesconocida);
    }

    [Theory]
    [InlineData("SMTP")]
    [InlineData("Buzón")]
    [InlineData("Histórico")]
    [InlineData("Prioridad")]
    public async Task La_salida_de_diciembre_precede_al_alta_de_enero(string via)
    {
        var historia = new Historia();
        var salida = Enero.InicioUtc.AddSeconds(-1);
        var registro = via == "Prioridad" ? salida.AddSeconds(5) : salida.AddHours(24);
        historia.Enviar(via, salida, registro, via == "Prioridad" ? Centro : null, ClienteEmpresarial);
        var altas = await historia.MedirAsync(Enero.InicioUtc.AddSeconds(1));
        altas.Values.Should().OnlyContain(m => m == MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData("SMTP")]
    [InlineData("Buzón")]
    [InlineData("Histórico")]
    public async Task La_Empresa_contraparte_deja_duda_general(string via)
    {
        var historia = new Historia();
        var salida = Enero.InicioUtc.AddDays(1);
        historia.Enviar(via, salida, salida.AddHours(24), null, null);
        var altas = await historia.MedirAsync(salida.AddHours(3));
        altas.Values.Should().OnlyContain(m => m == MotivoAltaCentro.ActividadDesconocida);
    }

    [Theory]
    [InlineData("SMTP")]
    [InlineData("Buzón")]
    [InlineData("Buzón previo")]
    public async Task Dos_registros_en_orden_inverso_conservan_la_primera_entrega_de_cada_envio(string via)
    {
        var historia = new Historia();
        var salida = Enero.InicioUtc.AddDays(3);
        historia.Enviar(via, salida.AddHours(2), salida.AddHours(3), null, OtroClienteEmpresarial);
        historia.Enviar(via, salida, salida.AddHours(4), null, ClienteEmpresarial, segundaEntrega: salida.AddHours(2));
        var altas = await historia.MedirAsync(salida.AddHours(1));
        altas[Centro].Should().Be(MotivoAltaCentro.ActividadDesconocida);
        altas[OtroCentro].Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData("Histórico")]
    [InlineData("Sin enlace")]
    [InlineData("Prioridad")]
    public async Task Sin_identidad_de_destino_hay_duda_global_solo_en_el_instante_de_salida(string via)
    {
        var salida = Enero.InicioUtc.AddDays(1);
        foreach (var baja in new[] { salida.AddSeconds(-1), salida, salida.AddSeconds(1) })
        {
            var historia = new Historia();
            if (via == "Prioridad")
                historia.SinAnotacion("PrioridadValidacion", salida);
            else
                historia.Enviar(via, salida, salida.AddHours(1), Centro, ClienteEmpresarial);
            var altas = await historia.MedirAsync(baja);
            var esperado = baja < salida ? MotivoAltaCentro.SinActividad : MotivoAltaCentro.ActividadDesconocida;
            altas.Values.Should().OnlyContain(m => m == esperado);
        }
    }

    [Fact]
    public async Task Cada_entrega_smtp_cuenta_incluso_si_la_primera_cayo_durante_la_baja()
    {
        var historia = new Historia();
        var salida = Enero.InicioUtc.AddDays(3);
        historia.Interrumpir(salida.AddMinutes(-1), salida.AddMinutes(1));
        historia.Enviar("SMTP", salida, salida.AddHours(4), null, ClienteEmpresarial, segundaEntrega: salida.AddHours(2));
        var altas = await historia.MedirAsync(salida.AddHours(3));
        altas[Centro].Should().Be(MotivoAltaCentro.ActividadDesconocida);
        altas[OtroCentro].Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData("SMTP", 227)]
    [InlineData("Buzón", 211)]
    [InlineData("Prioridad", 202)]
    public async Task Historias_al_azar_con_bajas_restauraciones_y_cambio_de_mes(string via, int semilla)
    {
        var azar = new Random(semilla);
        DateTime Instante(int paso) => via == "Prioridad"
            ? Enero.FinUtc.AddSeconds(paso - 1800) : Enero.FinUtc.AddMinutes(paso - 1800);
        for (var caso = 0; caso < 120; caso++)
        {
            var historia = new Historia();
            var salida = caso % 4 == 0 ? 1796 : azar.Next(600, 1797);
            var registro = salida + azar.Next(5, via == "Prioridad" ? 61 : 1441);
            var conCentro = via == "Prioridad" || azar.Next(2) == 0;
            var sucesos = new List<(int Paso, string Hecho)> { (salida, "Salida"), (registro, "Registro") };
            var baja = caso % 2 == 0 ? azar.Next(salida, Math.Min(registro, 1797)) : azar.Next(1, salida + 1);
            var vuelta = azar.Next(baja + 1, 1799);
            var ultima = azar.Next(vuelta + 1, 1800);
            sucesos.Add((baja, "Baja"));
            sucesos.Add((vuelta, "Restauración"));
            sucesos.Add((ultima, "Baja"));

            // Oráculo por sucesos. En un empate se registra antes de dar de baja.
            var vivo = true;
            var esperado = MotivoAltaCentro.SinActividad;
            foreach (var (paso, hecho) in sucesos.OrderBy(s => s.Paso).ThenBy(s => s.Hecho == "Baja"))
            {
                if (paso >= 1800) break;
                switch (hecho)
                {
                    case "Salida":
                        if (vivo || paso == vuelta)
                            esperado = MotivoAltaCentro.ActividadDesconocida;
                        break;
                    case "Registro":
                        if (vivo || paso == vuelta)
                            esperado = conCentro ? MotivoAltaCentro.ConActividad : MotivoAltaCentro.ActividadDesconocida;
                        break;
                    case "Baja":
                        vivo = false;
                        break;
                    case "Restauración":
                        vivo = true;
                        break;
                }
            }

            historia.Enviar(via, Instante(salida), Instante(registro), conCentro ? Centro : null, ClienteEmpresarial);
            historia.Interrumpir(Instante(baja), Instante(vuelta));
            var altas = await historia.MedirAsync(Instante(ultima));
            altas[Centro].Should().Be(esperado, "semilla {0}, caso {1}, sucesos {2}", semilla, caso, sucesos);
            altas[OtroCentro].Should().Be(MotivoAltaCentro.SinActividad, "semilla {0}, caso {1}", semilla, caso);

            // Repetir la cronología sin registro de éxito. A veces el intento se demora
            // hasta el segundo instante sorteado, incluso si ya es febrero.
            var intento = caso % 3 == 0 ? registro : salida;
            foreach (var incierto in new[] { true, false })
            {
                var fallo = new Historia();
                fallo.IntentarSinConfirmacion(via, Instante(salida), Instante(intento), incierto);
                fallo.Interrumpir(Instante(baja), Instante(vuelta));

                // Oráculo por intervalos, sin consultar la auditoría. Sin cabecera de reclamación
                // no se conoce ni el Centro ni el Cliente empresarial. La prioridad sí identifica el Centro.
                var duda = incierto && intento < 1800 && intento <= ultima;
                var dudaEnCentro = duda && (intento <= baja || intento >= vuelta);
                var dudaEnOtros = duda && via != "Prioridad";
                var motivos = await fallo.MedirAsync(Instante(ultima));
                motivos.Should().NotContainKey(PropioInbound);
                var contexto = $"vía {via}, semilla {semilla}, caso {caso}, intento {intento}, incierto {incierto}, " +
                    $"baja {baja}, restauración {vuelta}, última baja {ultima}";
                motivos[Centro].Should().Be(
                    dudaEnCentro ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.SinActividad, contexto);
                var otros = dudaEnOtros ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.SinActividad;
                motivos[fallo.Vecino].Should().Be(otros, contexto);
                motivos[OtroCentro].Should().Be(otros, contexto);
            }
        }
    }

    internal static async Task ComprobarSalidaAsync(
        IEnumerable<RegistroAuditoria> salidas, Guid? centroId, Guid? envioId, bool incierta, DateTime inicioUtc, DateTime entregaUtc)
    {
        var fecha = Enero.InicioUtc.AddDays(5);
        foreach (var bajaPosterior in new[] { false, true })
        {
            var historia = new Historia();
            if (envioId.HasValue)
                historia.CrearEnvio(envioId.Value, fecha.AddMinutes(-1));
            foreach (var salida in salidas)
            {
                salida.FechaUtc.Should().BeOnOrAfter(inicioUtc).And.BeOnOrBefore(entregaUtc);
                historia.Incorporar(salida, fecha);
            }

            var motivos = await historia.MedirAsync(fecha.AddSeconds(bajaPosterior ? 30 : -30));
            motivos.Should().NotContainKey(PropioInbound);
            var duda = incierta && bajaPosterior;
            motivos[Centro].Should().Be(duda ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.SinActividad);
            motivos[historia.Vecino].Should().Be(duda && centroId is null
                ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.SinActividad);
            motivos[OtroCentro].Should().Be(motivos[historia.Vecino]);
        }
    }

    private sealed partial class Historia : IAuditoriaQueryContext
    {
        private readonly Guid tenant = Guid.NewGuid();
        private readonly Guid usuario = Guid.NewGuid();
        private readonly List<RegistroAuditoria> registros = [];
        public Guid Vecino { get; } = Guid.NewGuid();
        public IQueryable<RegistroAuditoria> RegistrosAuditoria => new TestAsyncQueryable<RegistroAuditoria>(registros.AsQueryable());
        public IQueryable<RegistroAccesoDocumentoSensible> RegistrosAccesoDocumentoSensible => throw new NotSupportedException();

        private void Anotar(string tipo, Guid id, DateTime fecha, object datos, bool cambio = false, Guid? propietario = null,
            bool aceptado = false)
        {
            var accion = aceptado ? RegistroAuditoria.AccionSalidaAceptada
                : tipo == "Mensaje" ? RegistroAuditoria.AccionExportacion : cambio ? "Modificado" : "Creado";
            var fila = new RegistroAuditoria(tipo, id, accion, cambio ? "{}" : null, JsonSerializer.Serialize(datos),
                usuario, TipoActorAuditoria.Persona, actorRealUsuarioId: usuario);
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(fila, propietario ?? tenant);
            typeof(RegistroAuditoria).GetProperty(nameof(RegistroAuditoria.FechaUtc))!.SetValue(fila, fecha);
            registros.Add(fila);
        }

        public void Enviar(string via, DateTime salida, DateTime registro, Guid? centro, Guid? clienteEmpresarial,
            DateTime? segundaEntrega = null, bool anotarSolicitud = true)
        {
            var envio = Guid.NewGuid();
            var reclamacion = Guid.NewGuid();
            if (via == "Prioridad")
            {
                Anotar("Mensaje", Guid.Empty, salida, new { criterios = new { origen = "PrioridadValidacion", centroId = centro } },
                    aceptado: true);
                if (anotarSolicitud)
                    Anotar("SolicitudPrioridadDocumento", reclamacion, registro, new { CentroId = centro });
                return;
            }

            if (via == "SMTP")
            {
                if (segundaEntrega is { } copia)
                    Anotar("EnvioReclamacion", envio, copia, new { _entregadosEnCopia = new[] { "***" } }, true);
                Anotar("EnvioReclamacion", envio, salida, new { _entregados = new[] { "***" } }, true);
            }
            else
            {
                var criterios = new { origen = "Reclamacion", envioReclamacionId = via == "Histórico" ? (Guid?)null : envio };
                Anotar("Mensaje", Guid.Empty, salida, new { criterios }, aceptado: via == "Buzón");
                if (via != "Sin apunte")
                    Anotar("EnvioReclamacion", envio, salida.AddSeconds(1), new { ConversacionId = Guid.Empty }, true);
            }

            if (via != "Sin enlace")
                Anotar("EnvioReclamacion", envio, registro, new { ReclamacionDocumentalId = reclamacion }, true);
            Anotar("ReclamacionDocumental", reclamacion, registro, new { ClienteId = clienteEmpresarial, CentroId = centro });
            Anotar("ReclamacionDocumental", reclamacion, registro, new { ClienteId = OtroClienteEmpresarial },
                propietario: Guid.NewGuid());
        }

        public void CrearEnvio(Guid id, DateTime fecha) => Anotar("EnvioReclamacion", id, fecha, new { });

        public void IntentarSinConfirmacion(string via, DateTime inicio, DateTime salida, bool incierto)
        {
            Guid? centroId = via == "Prioridad" ? Centro : null;
            Guid? envioReclamacionId = centroId.HasValue ? null : Guid.NewGuid();
            var origen = centroId.HasValue ? "PrioridadValidacion" : "Reclamacion";
            if (envioReclamacionId is { } envio)
                CrearEnvio(envio, inicio.AddSeconds(-2));
            if (via != "SMTP")
                Anotar("Mensaje", Guid.Empty, salida.AddSeconds(-1),
                    new { criterios = new { origen, centroId, envioReclamacionId, intento = "true" } });

            // El rechazo claro conserva solo los apuntes previos. Ningún fallo acredita una entrega.
            if (!incierto) return;
            var datos = JsonSerializer.Serialize(new { criterios = new { origen, centroId, envioReclamacionId } });
            Incorporar(RegistroAuditoria.SalidaMensaje(salida, confirmada: false, datos, usuario,
                TipoActorAuditoria.Persona, usuario, TipoViaAccesoAuditoria.Normal, null), salida);
        }

        public void Incorporar(RegistroAuditoria salida, DateTime fecha)
        {
            var fila = new RegistroAuditoria(salida.EntidadTipo, salida.EntidadId, salida.Accion, salida.DatosAntes,
                salida.DatosDespues, usuario, TipoActorAuditoria.Persona, actorRealUsuarioId: usuario);
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(fila, tenant);
            typeof(RegistroAuditoria).GetProperty(nameof(RegistroAuditoria.FechaUtc))!.SetValue(fila, fecha);
            registros.Add(fila);
        }

        public void Interrumpir(DateTime baja, DateTime vuelta)
        {
            Anotar("Centro", Centro, baja, new { EliminadoEnUtc = baja }, true);
            Anotar("Centro", Centro, vuelta, new { EstaEliminado = false }, true);
        }

        public async Task<Dictionary<Guid, MotivoAltaCentro>> MedirAsync(DateTime baja)
        {
            CentroMedido Crear(Guid id, Guid clienteEmpresarial, ViaAltaCentro via = ViaAltaCentro.Outbound)
            {
                Anotar("Centro", id, Enero.InicioUtc, new { CreadoEnUtc = Enero.InicioUtc });
                Anotar("Centro", id, baja, new { EliminadoEnUtc = baja }, true);
                return new CentroMedido(id, clienteEmpresarial, "Norte", new VidaDeRegistro
                {
                    CreadoEnUtc = Enero.InicioUtc,
                    EstaEliminado = true,
                    EliminadoEnUtc = baja,
                }, via);
            }

            CentroMedido[] centros = [Crear(Centro, ClienteEmpresarial), Crear(Vecino, ClienteEmpresarial),
                Crear(OtroCentro, OtroClienteEmpresarial), Crear(PropioInbound, ClienteEmpresarial, ViaAltaCentro.PropioInbound)];
            var actividad = await AltasDeCentro.LeerActividadAsync(this, tenant, centros,
                Enero.InicioUtc, Enero.FinUtc, null, default);
            return AltasDeCentro.Resolver(new MesAMedir(Enero, Enero.FinUtc), centros, actividad)!
                .ToDictionary(a => a.CentroId!.Value, a => a.Motivo);
        }
    }
}
