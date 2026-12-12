using System.Reflection;
using CaeManager.Domain.Inbound.AccesoFisico;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.AccesoFisico;

/// <summary>
/// Invariantes de la fila de bitácora de acceso físico (AF-06a): la registra exactamente una persona o un punto de acceso,
/// sin conexión exige la fecha de los datos de la instantánea, la salida automática no se crea todavía (AF-10) y no hay
/// ninguna vía pública que cambie una fila ya creada. La base repite lo esencial con los CHECK y el trigger de
/// RegistrosAcceso (RegistrosAccesoBajoRuntimeTests).
/// </summary>
public class RegistroAccesoTests
{
    private static readonly DateTime Ocurrido = new(2026, 11, 23, 7, 58, 0, DateTimeKind.Utc);
    private static readonly DateTime Registrado = new(2026, 11, 23, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly Guid Punto = Guid.NewGuid();

    private static RegistroAcceso.LugarRegistroAcceso Lugar() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    private static RegistroAcceso.Sujeto Sujeto(string nombre = "Ana Pérez") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), nombre);

    private static RegistroAcceso Registrar(
        TipoRegistroAcceso tipo = TipoRegistroAcceso.Entrada,
        MedioRegistroAcceso medio = MedioRegistroAcceso.PorteriaWeb,
        RegistroAcceso.LugarRegistroAcceso? lugar = null,
        RegistroAcceso.Sujeto? sujeto = null,
        VeredictoRegistroAcceso veredicto = VeredictoRegistroAcceso.Autorizado,
        DateTime? ocurrido = null,
        DateTime? registrado = null,
        Guid? usuario = null,
        Guid? punto = null,
        bool sinQuienRegistra = false,
        Guid? clave = null,
        DateTime? fechaDatos = null) =>
        RegistroAcceso.Registrar(
            tipo, medio, lugar ?? Lugar(), sujeto ?? Sujeto(), veredicto, ocurrido ?? Ocurrido, registrado ?? Registrado,
            sinQuienRegistra ? null : usuario ?? (punto is null ? Usuario : null), punto, clave ?? Guid.NewGuid(), fechaDatos);

    [Fact]
    public void Registrar_copia_lugar_sujeto_horas_y_quien_registra_y_recorta_el_nombre()
    {
        var lugar = Lugar();
        var sujeto = Sujeto("  Ana Pérez  ");
        var clave = Guid.NewGuid();

        var registro = Registrar(lugar: lugar, sujeto: sujeto,
            veredicto: VeredictoRegistroAcceso.AutorizadoEnTolerancia, usuario: Usuario, clave: clave);

        (registro.CentroId, registro.ContratoAccesoId, registro.EmpresaContratistaId)
            .Should().Be((lugar.CentroId, lugar.ContratoAccesoId, lugar.EmpresaContratistaId));
        (registro.CredencialId, registro.TenantOrigenId, registro.TrabajadorOrigenId)
            .Should().Be((sujeto.CredencialId, sujeto.TenantOrigenId, sujeto.TrabajadorOrigenId));
        registro.SujetoNombre.Should().Be("Ana Pérez");
        registro.Tipo.Should().Be(TipoRegistroAcceso.Entrada);
        registro.Medio.Should().Be(MedioRegistroAcceso.PorteriaWeb);
        registro.VeredictoAlRegistrar.Should().Be(VeredictoRegistroAcceso.AutorizadoEnTolerancia);
        (registro.OcurridoEnUtc, registro.RegistradoEnUtc).Should().Be((Ocurrido, Registrado));
        (registro.RegistradoPorUsuarioId, registro.PuntoDeAccesoId).Should().Be((Usuario, (Guid?)null));
        registro.ClaveIdempotencia.Should().Be(clave);
        registro.FechaDatosInstantaneaUtc.Should().BeNull();
    }

    private static RegistroAcceso Salir(RegistroAcceso? ultimo, RegistroAcceso.Sujeto sujeto,
        VeredictoRegistroAcceso veredicto = VeredictoRegistroAcceso.NoAutorizado, Guid? clave = null) =>
        RegistroAcceso.RegistrarSalida(ultimo, MedioRegistroAcceso.PorteriaWeb, sujeto, veredicto,
            Ocurrido.AddHours(8), Registrado.AddHours(8), Usuario, null, clave ?? Guid.NewGuid());

    [Theory]
    [InlineData(-1, 0, true)]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, false)]
    public void Solo_se_corrige_la_salida_anterior_a_la_entrada(int horasRecibidas, int horasEfectivas, bool corregida)
    {
        var sujeto = Sujeto();
        var entrada = Registrar(sujeto: sujeto);
        var registro = Registrado.AddHours(2);

        var salida = RegistroAcceso.RegistrarSalida(entrada, MedioRegistroAcceso.SinConexion, sujeto,
            VeredictoRegistroAcceso.NoAutorizado, Ocurrido.AddHours(horasRecibidas), registro, Usuario, null,
            Guid.NewGuid(), Ocurrido.AddDays(-1));

        entrada.HoraCorregida.Should().BeFalse();
        salida.OcurridoEnUtc.Should().Be(Ocurrido.AddHours(horasEfectivas));
        salida.HoraCorregida.Should().Be(corregida);
        salida.RegistradoEnUtc.Should().Be(registro);
        RegistroAcceso.EsEntradaAbierta(salida).Should().BeFalse();
    }

    [Fact]
    public void La_entrada_y_la_salida_llevan_su_accion_de_alta_en_la_auditoria_O0_1()
    {
        var sujeto = Sujeto();
        var entrada = Registrar(sujeto: sujeto);
        var salida = Salir(entrada, sujeto);

        AccionAlta(entrada).Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionEntradaRegistrada);
        AccionAlta(salida).Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionSalidaRegistrada);
        ((CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria)entrada).PropiedadesSensiblesAuditoria
            .Should().Equal(nameof(RegistroAcceso.SujetoNombre));
    }

    private static string? AccionAlta(RegistroAcceso registro) =>
        ((CaeManager.Domain.Auditoria.IAccionAuditoriaAlta)registro).AccionAuditoriaAlta;

    [Fact]
    public void La_salida_cierra_la_entrada_abierta_en_su_lugar_aunque_ya_no_este_autorizado_D_4()
    {
        var lugar = Lugar();
        var sujeto = Sujeto();
        var entrada = Registrar(lugar: lugar, sujeto: sujeto);
        var otraCredencial = sujeto with { CredencialId = Guid.NewGuid(), Nombre = "Ana Pérez García" };

        var salida = Salir(entrada, otraCredencial);

        salida.Tipo.Should().Be(TipoRegistroAcceso.Salida);
        salida.VeredictoAlRegistrar.Should().Be(VeredictoRegistroAcceso.NoAutorizado, "una salida se admite aunque ya no esté autorizado (D-4)");
        (salida.CentroId, salida.ContratoAccesoId, salida.EmpresaContratistaId)
            .Should().Be((lugar.CentroId, lugar.ContratoAccesoId, lugar.EmpresaContratistaId), "la salida es del lugar de su entrada");
        salida.CredencialId.Should().Be(otraCredencial.CredencialId, "la persona puede salir con una credencial reemitida");
        RegistroAcceso.EsEntradaAbierta(salida).Should().BeFalse();
        RegistroAcceso.EsEntradaAbierta(entrada).Should().BeTrue();
    }

    [Fact]
    public void No_hay_salida_sin_entrada_abierta()
    {
        var sujeto = Sujeto();
        var entrada = Registrar(sujeto: sujeto);
        var salida = Salir(entrada, sujeto);

        FluentActions.Invoking(() => Salir(null, sujeto)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => Salir(salida, sujeto)).Should().Throw<InvalidOperationException>("la entrada ya está cerrada");
        FluentActions.Invoking(() => Registrar(TipoRegistroAcceso.Salida)).Should().Throw<ArgumentException>()
            .WithParameterName("tipo");
    }

    [Fact]
    public void La_salida_es_del_mismo_Trabajador_del_mismo_Tenant_que_la_entrada()
    {
        var sujeto = Sujeto();
        var entrada = Registrar(sujeto: sujeto);

        FluentActions.Invoking(() => Salir(entrada, sujeto with { TrabajadorOrigenId = Guid.NewGuid() }))
            .Should().Throw<ArgumentException>().WithParameterName("sujeto");
        FluentActions.Invoking(() => Salir(entrada, sujeto with { TenantOrigenId = Guid.NewGuid() }))
            .Should().Throw<ArgumentException>().WithParameterName("sujeto");
    }

    [Fact]
    public void La_entrada_lleva_la_participacion_de_su_lugar_y_la_salida_copia_la_de_su_entrada()
    {
        // IN-44, parte 2c2: la participación la escribe el dominio; la salida no la recalcula, es la de la entrada que cierra.
        var participacion = Guid.NewGuid();
        var sujeto = Sujeto();
        var entrada = Registrar(lugar: Lugar() with { ParticipacionContratoAccesoId = participacion }, sujeto: sujeto);

        entrada.ParticipacionContratoAccesoId.Should().Be(participacion);
        Salir(entrada, sujeto).ParticipacionContratoAccesoId.Should().Be(participacion);
    }

    [Fact]
    public void Sin_participacion_en_el_lugar_el_registro_la_deja_sin_citar_y_una_vacia_se_rechaza()
    {
        var sujeto = Sujeto();
        var entrada = Registrar(sujeto: sujeto);

        entrada.ParticipacionContratoAccesoId.Should().BeNull("la elige la base al insertar");
        Salir(entrada, sujeto).ParticipacionContratoAccesoId.Should().BeNull();
        FluentActions.Invoking(() => Registrar(lugar: Lugar() with { ParticipacionContratoAccesoId = Guid.Empty }))
            .Should().Throw<ArgumentException>().WithParameterName("lugar");
    }

    [Fact]
    public void La_salida_con_token_caducado_exige_la_entrada_abierta_de_esa_misma_credencial_DI_4()
    {
        var sujeto = Sujeto();
        var entrada = Registrar(sujeto: sujeto);
        var salida = Salir(entrada, sujeto);

        RegistroAcceso.EsEntradaAbiertaDeLaCredencial(entrada, sujeto.CredencialId).Should().BeTrue();
        RegistroAcceso.EsEntradaAbiertaDeLaCredencial(entrada, Guid.NewGuid()).Should()
            .BeFalse("la entrada abierta de otra credencial del mismo Trabajador no basta con el token caducado");
        RegistroAcceso.EsEntradaAbiertaDeLaCredencial(salida, sujeto.CredencialId).Should().BeFalse("la entrada ya se cerró");
        RegistroAcceso.EsEntradaAbiertaDeLaCredencial(null, sujeto.CredencialId).Should().BeFalse("no hay entrada");
    }

    // Apoyo de la decisión del 2026-11-25 (la regla en sí se prueba en Application, ComprobarCredencialTests.SalidaSiempre.cs):
    // la bitácora no mira el estado de la credencial, solo su Id. Lo que fija este test es que Revocar, Caducar y Regenerar
    // conservan ese Id, así que la entrada abierta sigue siendo «de esa credencial»; una credencial reemitida es otra (otro Id).
    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public void Revocar_caducar_o_regenerar_conservan_el_Id_y_la_entrada_abierta_sigue_siendo_de_esa_credencial(string caso)
    {
        var credencial = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(Guid.NewGuid(), Guid.NewGuid(), "Ana Pérez", "12345678Z"), Usuario, Ocurrido.AddDays(-1), serieAnterior: null);
        var sujeto = new RegistroAcceso.Sujeto(credencial.Id, credencial.TenantOrigenId, credencial.TrabajadorOrigenId, credencial.SujetoNombre);
        var entrada = Registrar(sujeto: sujeto);
        switch (caso)
        {
            case "revocada": credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, Usuario, Ocurrido.AddHours(1)); break;
            case "caducada": credencial.Caducar(Ocurrido.AddHours(1)); break;
            case "serie antigua": credencial.Regenerar("Ana Pérez", "12345678Z", Usuario, Ocurrido.AddHours(1)); break;
        }

        RegistroAcceso.EsEntradaAbiertaDeLaCredencial(entrada, credencial.Id).Should().BeTrue();
        var salida = Salir(entrada, sujeto, VeredictoRegistroAcceso.NoAutorizado);
        (salida.Tipo, salida.VeredictoAlRegistrar, salida.CredencialId)
            .Should().Be((TipoRegistroAcceso.Salida, VeredictoRegistroAcceso.NoAutorizado, credencial.Id));
        RegistroAcceso.EsEntradaAbiertaDeLaCredencial(salida, credencial.Id).Should().BeFalse("sin entrada abierta no hay salida");

        var reemitida = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(credencial.TenantOrigenId, credencial.TrabajadorOrigenId, "Ana Pérez", "12345678Z"), Usuario, Ocurrido, serieAnterior: null);
        RegistroAcceso.EsEntradaAbiertaDeLaCredencial(entrada, reemitida.Id).Should().BeFalse("la reemitida es otra credencial");
    }

    [Fact]
    public void Un_lector_de_tercero_exige_su_punto_de_acceso()
    {
        FluentActions.Invoking(() => Registrar(medio: MedioRegistroAcceso.LectorTercero)).Should().Throw<ArgumentException>()
            .WithParameterName("puntoDeAccesoId");
    }

    [Theory]
    [InlineData(MedioRegistroAcceso.PorteriaWeb)]
    [InlineData(MedioRegistroAcceso.Manual)]
    public void Solo_sin_conexion_lleva_fecha_de_datos(MedioRegistroAcceso medio) =>
        FluentActions.Invoking(() => Registrar(medio: medio, fechaDatos: Ocurrido.AddHours(-1))).Should().Throw<ArgumentException>()
            .WithParameterName("fechaDatosInstantaneaUtc");

    [Fact]
    public void El_lector_de_tercero_con_punto_rechaza_la_fecha_de_datos_de_una_instantanea() =>
        FluentActions.Invoking(() => Registrar(medio: MedioRegistroAcceso.LectorTercero, punto: Punto, fechaDatos: Ocurrido.AddHours(-1)))
            .Should().Throw<ArgumentException>().WithParameterName("fechaDatosInstantaneaUtc");

    [Fact]
    public void Un_punto_de_acceso_registra_sin_persona()
    {
        var registro = Registrar(medio: MedioRegistroAcceso.LectorTercero, punto: Punto);

        (registro.RegistradoPorUsuarioId, registro.PuntoDeAccesoId).Should().Be(((Guid?)null, Punto));
    }

    [Fact]
    public void Lo_registra_exactamente_uno_ni_los_dos_ni_ninguno()
    {
        FluentActions.Invoking(() => Registrar(usuario: Usuario, punto: Punto)).Should().Throw<ArgumentException>()
            .WithMessage("*exactamente uno*");
        FluentActions.Invoking(() => Registrar(sinQuienRegistra: true)).Should().Throw<ArgumentException>()
            .WithMessage("*exactamente uno*");
        FluentActions.Invoking(() => Registrar(usuario: Guid.Empty)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Registrar(sinQuienRegistra: true, punto: Guid.Empty)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Sin_conexion_exige_la_fecha_de_los_datos_de_la_instantanea()
    {
        FluentActions.Invoking(() => Registrar(medio: MedioRegistroAcceso.SinConexion)).Should().Throw<ArgumentException>()
            .WithParameterName("fechaDatosInstantaneaUtc");

        var fecha = Ocurrido.AddHours(-20);
        Registrar(medio: MedioRegistroAcceso.SinConexion, fechaDatos: fecha).FechaDatosInstantaneaUtc.Should().Be(fecha);
    }

    [Theory]
    [InlineData(MedioRegistroAcceso.PorteriaWeb)]
    [InlineData(MedioRegistroAcceso.Manual)]
    public void Con_conexion_no_necesita_fecha_de_datos(MedioRegistroAcceso medio) =>
        Registrar(medio: medio).FechaDatosInstantaneaUtc.Should().BeNull();

    [Fact]
    public void La_salida_automatica_no_se_crea_hasta_que_AF_10_fije_su_medio_y_su_actor()
    {
        FluentActions.Invoking(() => Registrar(TipoRegistroAcceso.SalidaAutomatica)).Should().Throw<ArgumentException>()
            .WithParameterName("tipo");
    }

    [Fact]
    public void Rechaza_ids_vacios_nombre_vacio_o_largo_valores_fuera_del_enum_y_horas_no_UTC()
    {
        var lugar = Lugar();
        var sujeto = Sujeto();
        var casos = new Func<RegistroAcceso>[]
        {
            () => Registrar(lugar: lugar with { CentroId = Guid.Empty }),
            () => Registrar(lugar: lugar with { ContratoAccesoId = Guid.Empty }),
            () => Registrar(lugar: lugar with { EmpresaContratistaId = Guid.Empty }),
            () => Registrar(sujeto: sujeto with { CredencialId = Guid.Empty }),
            () => Registrar(sujeto: sujeto with { TenantOrigenId = Guid.Empty }),
            () => Registrar(sujeto: sujeto with { TrabajadorOrigenId = Guid.Empty }),
            () => Registrar(sujeto: sujeto with { Nombre = "  " }),
            () => Registrar(sujeto: sujeto with { Nombre = new string('a', RegistroAcceso.LongitudMaximaSujetoNombre + 1) }),
            () => Registrar(clave: Guid.Empty),
            () => Registrar((TipoRegistroAcceso)99),
            () => Registrar(medio: (MedioRegistroAcceso)99),
            () => Registrar(veredicto: (VeredictoRegistroAcceso)99),
            () => Registrar(ocurrido: DateTime.SpecifyKind(Ocurrido, DateTimeKind.Unspecified)),
            () => Registrar(registrado: DateTime.SpecifyKind(Registrado, DateTimeKind.Local)),
            () => Registrar(medio: MedioRegistroAcceso.SinConexion, fechaDatos: DateTime.SpecifyKind(Ocurrido, DateTimeKind.Unspecified)),
        };

        foreach (var caso in casos)
            FluentActions.Invoking(caso).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, null!, sujeto,
            VeredictoRegistroAcceso.Autorizado, Ocurrido, Registrado, Usuario, null, Guid.NewGuid())).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void No_expone_ninguna_via_publica_para_cambiar_una_fila_ya_creada()
    {
        var metodos = typeof(RegistroAcceso)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .ToList();
        var setters = typeof(RegistroAcceso).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is { IsPublic: true })
            .ToList();

        // DeclaredOnly deja fuera la base: se fija que es EntidadConTenant, sin el borrado lógico de EntidadBase.
        typeof(RegistroAcceso).BaseType.Should().Be(typeof(CaeManager.Domain.Common.EntidadConTenant));
        metodos.Should().BeEmpty("la bitácora es de solo inserción: una corrección es otra fila");
        setters.Should().BeEmpty();
    }
}
