using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Localization;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El adaptador de «Quién lee mis documentos» (B-09b) solo traduce: el lector se identifica por su Tenant TCE (deuda
/// terminológica: la interfaz lo llama <c>clienteEmpresarialId</c>), un Tenant TCE sin razón social única sale con un texto
/// neutro y no con un nombre inventado, y cada acción va al Command que le toca con ese mismo identificador.
/// </summary>
public class QuienLeeTenantTecConBackendTests
{
    private static readonly Guid Tce = Guid.NewGuid();
    private static readonly Guid SinNombre = Guid.NewGuid();
    private static readonly Guid Revocacion = Guid.NewGuid();
    private static readonly Guid Consentimiento = Guid.NewGuid();

    [Theory]
    [InlineData("Development", null, true)]
    [InlineData("Development", "produccion", false)]
    [InlineData("Staging", null, false)]
    [InlineData("Production", null, false)]
    [InlineData("Production", "staging", true)]
    [InlineData("Production", "produccion", false)]
    public void La_publicacion_usa_el_entorno_y_el_despliegue_del_servidor_y_relee_la_opcion(string entorno, string? despliegue, bool habilitable)
    {
        // Mutantes: registrar siempre Development, leer otra clave o congelar el valor al arrancar.
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var servicios = new ServiceCollection();
        servicios.AddSingleton<IHostEnvironment>(new Entorno(entorno));
        servicios.AddSingleton<IConfiguration>(configuracion);
        servicios.AddInboundTenantTec();
        using var proveedor = servicios.BuildServiceProvider();
        var publicacion = proveedor.GetRequiredService<DisponibilidadAutorizacionUnica>();
        publicacion.Disponible.Should().BeFalse();
        configuracion["Despliegue:Identificador"] = despliegue;
        publicacion.Disponible.Should().BeFalse("el identificador solo no la enciende");
        configuracion["Inbound:AutorizacionUnica:Habilitada"] = "true";
        publicacion.Disponible.Should().Be(habilitable);
        configuracion["Inbound:AutorizacionUnica:Habilitada"] = "false";
        publicacion.Disponible.Should().BeFalse();
    }

    private sealed class Entorno(string nombre) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = nombre;
        public string ApplicationName { get; set; } = "CaeManager.Web.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static QuienLeeDto Panorama() => new(
        new ConsentimientoVigenteDto(Consentimiento, new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc), "v1", "Javier Lacasa"),
        [
            new TenantTceQuienLeeDto(Tce, "Logística Delta Sur S.A.", null, EstadoConfirmacionPar.Confirmado, 4,
                new DateTime(2026, 11, 12, 9, 30, 0, DateTimeKind.Utc),
                [
                    new ContratoQuienLeeDto(Guid.NewGuid(), Guid.NewGuid(), "Planta Norte", "Activo", new DateOnly(2026, 1, 1), null, true),
                    new ContratoQuienLeeDto(Guid.NewGuid(), Guid.NewGuid(), "Planta Norte", "Activo", new DateOnly(2026, 2, 1), null, true),
                    new ContratoQuienLeeDto(Guid.NewGuid(), Guid.NewGuid(), "Almacén Sur", "PendienteDeConfirmar", new DateOnly(2026, 3, 1), null, false),
                    new ContratoQuienLeeDto(Guid.NewGuid(), Guid.NewGuid(), "Almacén Este", "Activo", new DateOnly(2025, 1, 1), new DateOnly(2025, 6, 30), false),
                ],
                EstadoLecturaTenantTce.Lee),
            new TenantTceQuienLeeDto(SinNombre, null, new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc), EstadoConfirmacionPar.SinDecidir,
                0, null, [], EstadoLecturaTenantTce.RevocadaPorTi, Revocacion),
        ], TieneCuentaPropiaAdministradora: true);

    [Fact]
    public async Task Traduce_el_panorama_sin_inventar_nombres_y_con_el_Tenant_TCE_como_identificador()
    {
        var mediador = new MediatorFalso { Panorama = Panorama() };

        var panorama = await new QuienLeeTenantTecConBackend(mediador, new TextosFalsos()).ObtenerAsync();

        panorama.Should().NotBeNull();
        // La revocación global envía el id del consentimiento visto (E13).
        panorama!.Autorizacion.Should().Be(new AutorizacionUnicaTec(true, new DateOnly(2026, 11, 10), "Javier Lacasa", Consentimiento,
            new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc)));
        var lee = panorama.Clientes.Single(c => c.ClienteEmpresarialId == Tce);
        lee.Cliente.Should().Be("Logística Delta Sur S.A.");
        lee.ContratosActivos.Should().Be(2, "ni el pendiente de confirmar ni el vencido están en vigor");
        lee.Centros.Should().Equal(["Planta Norte"]);
        lee.Trabajadores.Should().Be(4);
        lee.Vehiculos.Should().Be(0, "la lectura no incluye ningún documento de vehículo");
        lee.UltimaLectura.Should().NotBeNull();
        lee.RevocadoEl.Should().BeNull();
        lee.Estado.Should().Be(EstadoLecturaClienteTec.Lee);
        var revocado = panorama.Clientes.Single(c => c.ClienteEmpresarialId == SinNombre);
        revocado.Cliente.Should().Be($"{TextosFalsos.Neutro} · QlAutorizacionEl · QlRevocadoEl");
        revocado.RevocadoEl.Should().Be(new DateOnly(2026, 10, 1));
        revocado.Estado.Should().Be(EstadoLecturaClienteTec.RevocadaPorTi);
    }

    [Theory]
    [InlineData(EstadoLecturaTenantTce.Lee, EstadoLecturaClienteTec.Lee)]
    [InlineData(EstadoLecturaTenantTce.RevocadaPorTi, EstadoLecturaClienteTec.RevocadaPorTi)]
    [InlineData(EstadoLecturaTenantTce.SinConfirmar, EstadoLecturaClienteTec.SinConfirmar)]
    [InlineData(EstadoLecturaTenantTce.Rechazado, EstadoLecturaClienteTec.Rechazado)]
    [InlineData(EstadoLecturaTenantTce.SinContratoEnVigor, EstadoLecturaClienteTec.SinContratoEnVigor)]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento, EstadoLecturaClienteTec.SinAutorizacion)]
    public async Task Cada_estado_de_lectura_llega_a_la_pantalla_sin_cambiar_de_significado(
        EstadoLecturaTenantTce estado, EstadoLecturaClienteTec esperado)
    {
        var mediador = new MediatorFalso
        {
            Panorama = new QuienLeeDto(null, [new TenantTceQuienLeeDto(Tce, "X", null, EstadoConfirmacionPar.Confirmado, 0, null, [], estado)],
                TieneCuentaPropiaAdministradora: true),
        };

        var panorama = await new QuienLeeTenantTecConBackend(mediador, new TextosFalsos()).ObtenerAsync();

        panorama!.Clientes.Single().Estado.Should().Be(esperado);
    }

    [Fact]
    public async Task El_selector_ordena_por_el_texto_visible_en_la_cultura_actual_y_desempata_por_Id()
    {
        var seguro = new DocumentoDelRegistroTec
        {
            DocumentoId = new Guid("00000000-0000-0000-0000-000000000001"),
            Tipo = "Seguro",
            FechaEmision = new DateOnly(2026, 5, 1),
            TitularDocumento = "Zoe",
        };
        var alvaro = seguro with { DocumentoId = new Guid("00000000-0000-0000-0000-000000000003"), TitularDocumento = "Álvaro" };
        var equivalente = alvaro with { DocumentoId = new Guid("00000000-0000-0000-0000-000000000002"), TitularDocumento = "A\u0301lvaro" };
        var mediador = new MediatorFalso
        {
            Panorama = Panorama() with { Registro = new RegistroAperturasDto([seguro, alvaro, equivalente], [], null) },
        };
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());
        var anterior = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("es-ES");
            var registro = (await servicio.RegistroAsync(new FiltroAperturas(Tce)))!;
            registro.Documentos.Keys.Should().Equal(equivalente.DocumentoId, alvaro.DocumentoId, seguro.DocumentoId);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = anterior;
        }
    }

    [Fact]
    public async Task El_registro_distingue_por_titular_los_documentos_del_mismo_tipo_y_fecha_y_conserva_las_bajas()
    {
        var ana = new DocumentoDelRegistroTec
        {
            DocumentoId = Guid.NewGuid(),
            Tipo = "Formación PRL",
            FechaEmision = new DateOnly(2026, 5, 1),
            TitularDocumento = "Ana Pérez",
        };
        var pau = ana with { DocumentoId = Guid.NewGuid(), TitularDocumento = "Pau Vidal" };
        var baja = ana with { DocumentoId = Guid.NewGuid(), TitularDocumento = null };
        var mediador = new MediatorFalso
        {
            Panorama = Panorama() with
            {
                Registro = new RegistroAperturasDto([ana, pau, baja],
                    [new AperturaDocumentoDto(ana.DocumentoId, DateTime.UtcNow, Guid.NewGuid()),
                     new AperturaDocumentoDto(baja.DocumentoId, DateTime.UtcNow, Guid.NewGuid())], null),
            },
        };
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());
        var registro = (await servicio.RegistroAsync(new FiltroAperturas(Tce)))!;
        registro.Documentos[ana.DocumentoId].Texto.Should().Contain("Formación PRL").And.Contain("Ana Pérez");
        registro.Documentos[pau.DocumentoId].Texto.Should().Contain("Formación PRL").And.Contain("Pau Vidal");
        registro.Documentos[baja.DocumentoId].Texto.Should().Contain("QlTitularNoDisponible");
        registro.Aperturas.Select(a => a.TitularDocumento).Should().Equal("Ana Pérez", "QlTitularNoDisponible");

        var pagina = (await servicio.RegistroAsync(new FiltroAperturas(Tce, IncluirOpciones: false)))!;
        pagina.Documentos.Should().BeEmpty();
        pagina.Aperturas.Should().Equal(registro.Aperturas);
    }

    [Fact]
    public async Task El_registro_envia_los_filtros_y_distingue_las_dos_horas_iguales_de_octubre_en_Madrid()
    {
        var documento = Guid.NewGuid();
        var primera = new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc);
        var filtro = new FiltroAperturas(Tce, documento, new DateOnly(2026, 10, 25));
        var mediador = new MediatorFalso();
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());
        servicio.RegistroDisponible.Should().BeTrue();
        (await servicio.RegistroAsync(filtro)).Should().BeNull("la denegación no equivale a cero aperturas");
        mediador.Panorama = Panorama() with
        {
            Registro = new RegistroAperturasDto(
                [new DocumentoDelRegistroTec { DocumentoId = documento, Tipo = "Seguro", FechaEmision = new DateOnly(2026, 5, 1) }],
                [new AperturaDocumentoDto(documento, primera.AddHours(1), Guid.NewGuid()),
                 new AperturaDocumentoDto(documento, primera, Guid.NewGuid())], null),
        };
        var registro = await servicio.RegistroAsync(filtro);
        mediador.Filtro.Should().Be(filtro);
        registro!.Aperturas.Select(a => a.Fecha).Should().Equal("25/10/2026 · 02:30:00 (UTC+01:00)", "25/10/2026 · 02:30:00 (UTC+02:00)");
        registro.Aperturas.Should().OnlyContain(a => a.Documento.Contains("Seguro"));
    }

    [Fact]
    public async Task Un_fallo_de_negocio_trae_su_motivo_en_el_idioma_de_la_pantalla_y_uno_desconocido_no()
    {
        var mediador = new MediatorFalso { Panorama = Panorama(), Resultado = Result.Fallo(ConsentimientoLecturaErrores.LecturaYaRevocada) };
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());

        var revocar = await servicio.RevocarAsync(Tce);
        revocar.Resultado.Should().Be(ResultadoAccionTec.Error);
        revocar.Mensaje.Should().Be("QlErrorYaRevocada");

        mediador.Resultado = Result.Fallo(ConsentimientoLecturaErrores.SinRevocacion);
        (await servicio.AutorizarAsync(SinNombre, Revocacion)).Mensaje.Should().Be("QlErrorSinRevocacion");

        // E03: la revocación vista ya no es la vigente.
        mediador.Resultado = Result.Fallo(ConsentimientoLecturaErrores.DecisionCambiada);
        var cambiada = await servicio.AutorizarAsync(SinNombre, Revocacion);
        cambiada.Resultado.Should().Be(ResultadoAccionTec.Error);
        cambiada.Mensaje.Should().Be("QlErrorDecisionCambiada");

        mediador.Resultado = Result.Fallo(ConsentimientoLecturaErrores.SinConsentimiento);
        var ausente = await servicio.RevocarAutorizacionUnicaAsync(Consentimiento);
        ausente.Resultado.Should().Be(ResultadoAccionTec.Error);
        ausente.Mensaje.Should().Be("QlErrorSinConsentimiento");

        // B9-2: el Administrador que opera la organización desde otra recibe su motivo, no el de «no eres Administrador».
        mediador.Resultado = Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia);
        (await servicio.RevocarAsync(Tce)).Mensaje.Should().Be("QlErrorSinCuentaPropia");

        mediador.Resultado = Result.Fallo(Error.Crear("Otro.Codigo", "texto interno"));
        (await servicio.RevocarAsync(Tce)).Mensaje.Should().BeNull("un código sin traducir cae al mensaje genérico de la página");
    }

    [Fact]
    public async Task Sin_panorama_no_hay_nada_que_mostrar_y_sin_consentimiento_no_hay_fecha_ni_autor()
    {
        (await new QuienLeeTenantTecConBackend(new MediatorFalso(), new TextosFalsos()).ObtenerAsync()).Should().BeNull();

        var sinConsentimiento = new MediatorFalso { Panorama = Panorama() with { Consentimiento = null } };
        (await new QuienLeeTenantTecConBackend(sinConsentimiento, new TextosFalsos()).ObtenerAsync())!.Autorizacion
            .Should().Be(new AutorizacionUnicaTec(false, null, null));
    }

    [Fact]
    public async Task Cada_accion_va_a_su_Command_con_el_identificador_mostrado_y_un_fallo_es_Error()
    {
        var mediador = new MediatorFalso { Panorama = Panorama() };
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());

        (await servicio.RevocarAsync(Tce)).Resultado.Should().Be(ResultadoAccionTec.Hecho);
        (await servicio.AutorizarAsync(SinNombre, Revocacion)).Resultado.Should().Be(ResultadoAccionTec.Hecho);

        (await servicio.RevocarAutorizacionUnicaAsync(Consentimiento)).Resultado.Should().Be(ResultadoAccionTec.Hecho);
        mediador.Enviados.Should().HaveCount(3);
        mediador.Enviados[0].Should().Be(new RevocarLecturaTenantTceCommand(Tce));
        mediador.Enviados[1].Should().Be(new RestablecerLecturaTenantTceCommand(SinNombre, Revocacion));
        mediador.Enviados[2].Should().Be(new RevocarConsentimientoLecturaCommand(Consentimiento));

        mediador.Resultado = Result.Fallo(Error.Crear("X", "fallo"));
        (await servicio.RevocarAsync(Tce)).Resultado.Should().Be(ResultadoAccionTec.Error);
    }

    [Fact]
    public async Task Cada_fila_lleva_la_revocacion_que_muestra_y_una_sin_revocar_no_lleva_ninguna()
    {
        // E03: dos panoramas del mismo día pueden mostrar revocaciones distintas del mismo Tenant TCE (R1 restablecida y R2
        // nueva); la fecha sola no las distingue, el identificador sí.
        var primero = Panorama();
        var mediador = new MediatorFalso { Panorama = primero };
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());
        var anterior = (await servicio.ObtenerAsync())!.Clientes;
        var nueva = Guid.NewGuid();
        mediador.Panorama = primero with { TenantsTce = [primero.TenantsTce.Single(t => t.RevocacionId != null) with { RevocacionId = nueva }] };
        var actual = (await servicio.ObtenerAsync())!.Clientes.Single();

        anterior.Single(c => c.ClienteEmpresarialId == SinNombre).RevocacionId.Should().Be(Revocacion);
        anterior.Single(c => c.ClienteEmpresarialId == Tce).RevocacionId.Should().BeNull();
        actual.RevocacionId.Should().Be(nueva);
    }

    [Fact]
    public async Task El_panorama_conserva_la_identificacion_y_distingue_los_datos_incompletos()
    {
        // Mutante: perder la identificación o el motivo por el que falta en el adaptador.
        var empresa = new EmpresaAutorizanteTec("Empresa propia", "B10380186");
        var mediador = new MediatorFalso { Panorama = new QuienLeeDto(null, [], true, empresa) };
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());
        (await servicio.ObtenerAsync())!.Autorizante.Should().Be(empresa);
        mediador.Panorama = new QuienLeeDto(null, [], true, DatosEmpresaIncompletos: true);
        (await servicio.ObtenerAsync())!.DatosEmpresaIncompletos.Should().BeTrue();
        mediador.Panorama = new QuienLeeDto(null, [], true);
        (await servicio.ObtenerAsync())!.DatosEmpresaIncompletos.Should().BeFalse();
    }

    [Fact]
    public async Task Conceder_envia_la_version_vista_y_traduce_sin_exponer_errores_internos()
    {
        var empresa = new EmpresaAutorizanteTec("Empresa leída", "B10380186");
        var mediador = new MediatorFalso();
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());

        // Mutante: reemplazar la versión antigua por la vigente en el adaptador.
        mediador.Resultado = Result.Fallo(ConsentimientoLecturaErrores.TextoCambiado);
        (await servicio.ConcederAutorizacionUnicaAsync("anterior", empresa)).Mensaje.Should().Be("QlTextoCambiado");
        mediador.Enviados.Should().ContainSingle().Which.Should().Be(new DarConsentimientoLecturaCommand("anterior", empresa));

        var version = TextoAutorizacionUnica.Vigente.Version;
        mediador.Resultado = Result.Fallo(ConsentimientoLecturaErrores.YaDado);
        (await servicio.ConcederAutorizacionUnicaAsync(version, empresa)).Mensaje.Should().Be("QlYaConcedida");
        mediador.Resultado = Result.Fallo(ConsentimientoLecturaErrores.NoDisponible);
        (await servicio.ConcederAutorizacionUnicaAsync(version, empresa)).Resultado.Should().Be(ResultadoAccionTec.NoDisponible);
        mediador.Resultado = Result.Fallo(Error.Crear("Otro", "texto interno"));
        (await servicio.ConcederAutorizacionUnicaAsync(version, empresa)).Mensaje.Should().BeNull();
    }

    private sealed class TextosFalsos : IStringLocalizer<TextosInboundTenantTec>
    {
        public const string Neutro = "texto neutro";

        public LocalizedString this[string name] => new(name, name == "QlClienteSinNombre" ? Neutro : name);

        public LocalizedString this[string name, params object[] arguments] => this[name];

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private sealed class MediatorFalso : IMediator
    {
        public FiltroAperturas? Filtro { get; private set; }
        public QuienLeeDto? Panorama { get; set; }
        public Result Resultado { get; set; } = Result.Exito();
        public List<object> Enviados { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerQuienLeeQuery consulta)
            {
                Filtro = consulta.Registro;
                return Task.FromResult((TResponse)(object?)Panorama!);
            }
            if (request is ObtenerAsignacionesSinContratoVisibleTecQuery)
                return Task.FromResult((TResponse)(object)Array.Empty<AsignacionSinContratoVisibleTecDto>());
            Enviados.Add(request);
            return Task.FromResult((TResponse)(object)Resultado);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
