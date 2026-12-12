using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Demuestra que <see cref="LexerCaddyfile"/> es fiel al lexer de Caddy 2.11.4 y 2.11.7
/// (lexer_test.go no cambia entre las dos, comprobado el 2026-12-04): son todos
/// los casos de <c>TestLexer</c> en
/// https://github.com/caddyserver/caddy/blob/v2.11.4/caddyconfig/caddyfile/lexer_test.go,
/// en su orden, con su entrada y sus tokens (línea y texto) o su mensaje de error.
/// Copyright 2015 Matthew Holt and The Caddy Authors, Apache License 2.0 (aviso completo
/// en LexerCaddyfile.cs); traducidos de Go a C# en 2026-12.
/// </summary>
public class LexerCaddyfileTests
{
    private static readonly (string Entrada, (int Linea, string Texto)[] Esperados)[] Casos =
    [
        ("host:123", [(1, "host:123")]),
        ("host:123\n\n\t\t\t\t\tdirective", [(1, "host:123"), (3, "directive")]),
        ("host:123 {\n\t\t\t\t\t\tdirective\n\t\t\t\t\t}", [(1, "host:123"), (1, "{"), (2, "directive"), (3, "}")]),
        ("host:123 { directive }", [(1, "host:123"), (1, "{"), (1, "directive"), (1, "}")]),
        ("host:123 {\n\t\t\t\t\t\t#comment\n\t\t\t\t\t\tdirective\n\t\t\t\t\t\t# comment\n\t\t\t\t\t\tfoobar # another comment\n\t\t\t\t\t}", [(1, "host:123"), (1, "{"), (3, "directive"), (5, "foobar"), (6, "}")]),
        ("host:123 {\n\t\t\t\t\t\t# hash inside string is not a comment\n\t\t\t\t\t\tredir / /some/#/path\n\t\t\t\t\t}", [(1, "host:123"), (1, "{"), (3, "redir"), (3, "/"), (3, "/some/#/path"), (4, "}")]),
        ("# comment at beginning of file\n# comment at beginning of line\nhost:123", [(3, "host:123")]),
        ("a \"quoted value\" b\n\t\t\t\t\tfoobar", [(1, "a"), (1, "quoted value"), (1, "b"), (2, "foobar")]),
        ("A \"quoted \\\"value\\\" inside\" B", [(1, "A"), (1, "quoted \"value\" inside"), (1, "B")]),
        ("An escaped \"newline\\\ninside\" quotes", [(1, "An"), (1, "escaped"), (1, "newline\\\ninside"), (2, "quotes")]),
        ("An escaped newline\\\noutside quotes", [(1, "An"), (1, "escaped"), (1, "newline"), (1, "outside"), (1, "quotes")]),
        ("line1\\\nescaped\nline2\nline3", [(1, "line1"), (1, "escaped"), (3, "line2"), (4, "line3")]),
        ("line1\\\nescaped1\\\nescaped2\nline4\nline5", [(1, "line1"), (1, "escaped1"), (1, "escaped2"), (4, "line4"), (5, "line5")]),
        ("\"unescapable\\ in quotes\"", [(1, "unescapable\\ in quotes")]),
        ("\"don't\\escape\"", [(1, "don't\\escape")]),
        ("\"don't\\\\escape\"", [(1, "don't\\\\escape")]),
        ("un\\escapable", [(1, "un\\escapable")]),
        ("A \"quoted value with line\n\t\t\t\t\tbreak inside\" {\n\t\t\t\t\t\tfoobar\n\t\t\t\t\t}", [(1, "A"), (1, "quoted value with line\n\t\t\t\t\tbreak inside"), (2, "{"), (3, "foobar"), (4, "}")]),
        ("\"C:\\php\\php-cgi.exe\"", [(1, "C:\\php\\php-cgi.exe")]),
        ("empty \"\" string", [(1, "empty"), (1, ""), (1, "string")]),
        ("skip those\r\nCR characters", [(1, "skip"), (1, "those"), (2, "CR"), (2, "characters")]),
        ("\uFEFF:8080", [(1, ":8080")]),
        ("simple `backtick quoted` string", [(1, "simple"), (1, "backtick quoted"), (1, "string")]),
        ("multiline `backtick\nquoted\n` string", [(1, "multiline"), (1, "backtick\nquoted\n"), (3, "string")]),
        ("nested `\"quotes inside\" backticks` string", [(1, "nested"), (1, "\"quotes inside\" backticks"), (1, "string")]),
        ("reverse-nested \"`backticks` inside\" quotes", [(1, "reverse-nested"), (1, "`backticks` inside"), (1, "quotes")]),
        ("heredoc <<EOF\ncontent\nEOF same-line-arg\n\t", [(1, "heredoc"), (1, "content"), (3, "same-line-arg")]),
        ("heredoc <<VERY-LONG-MARKER\ncontent\nVERY-LONG-MARKER same-line-arg\n\t", [(1, "heredoc"), (1, "content"), (3, "same-line-arg")]),
        ("heredoc <<EOF\nextra-newline\n\nEOF same-line-arg\n\t", [(1, "heredoc"), (1, "extra-newline\n"), (4, "same-line-arg")]),
        ("heredoc <<EOF\nEOF\n\tHERE same-line-arg\n\t", [(1, "heredoc"), (1, ""), (3, "HERE"), (3, "same-line-arg")]),
        ("heredoc <<EOF\n\t\tEOF same-line-arg\n\t", [(1, "heredoc"), (1, ""), (2, "same-line-arg")]),
        ("heredoc <<EOF\n\tcontent\n\tEOF same-line-arg\n\t", [(1, "heredoc"), (1, "content"), (3, "same-line-arg")]),
        ("prev-line\n\theredoc <<EOF\n\t\tmulti\n\t\tline\n\t\tcontent\n\tEOF same-line-arg\n\tnext-line\n\t", [(1, "prev-line"), (2, "heredoc"), (2, "\tmulti\n\tline\n\tcontent"), (6, "same-line-arg"), (7, "next-line")]),
        ("escaped-heredoc \\<< >>", [(1, "escaped-heredoc"), (1, "<<"), (1, ">>")]),
        ("not-a-heredoc <EOF\n\tcontent\n\t", [(1, "not-a-heredoc"), (1, "<EOF"), (2, "content")]),
        ("not-a-heredoc <<<EOF content", [(1, "not-a-heredoc"), (1, "<<<EOF"), (1, "content")]),
        ("not-a-heredoc \"<<\" \">>\"", [(1, "not-a-heredoc"), (1, "<<"), (1, ">>")]),
        ("not-a-heredoc << >>", [(1, "not-a-heredoc"), (1, "<<"), (1, ">>")]),
        ("not-a-heredoc <<HERE SAME LINE\n\tcontent\n\tHERE same-line-arg\n\t", [(1, "not-a-heredoc"), (1, "<<HERE"), (1, "SAME"), (1, "LINE"), (2, "content"), (3, "HERE"), (3, "same-line-arg")]),
        ("heredoc <<s\n\t\t\t\uFFFD\n\t\t\ts\n\t", [(1, "heredoc"), (1, "\uFFFD")]),
        ("\u000Aheredoc \u003C\u003C\u0073\u0073\u000A\u00BF\u0057\u0001\u0000\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u003D\u001F\u000A\u0073\u0073\u000A\u00BF\u0057\u0001\u0000\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u003D\u001F\u000A\u00BF\u00BF\u0057\u0001\u0000\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u003D\u001F", [(2, "heredoc"), (2, "\u00BF\u0057\u0001\u0000\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u003D\u001F"), (5, "\u00BF\u0057\u0001\u0000\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u003D\u001F"), (6, "\u00BF\u00BF\u0057\u0001\u0000\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u00FF\u003D\u001F")]),
        ("heredoc <<EOF\nThe next line is a blank line\n\nThe previous line is a blank line\nEOF", [(1, "heredoc"), (1, "The next line is a blank line\n\nThe previous line is a blank line")]),
        ("heredoc <<EOF\n\tOne tab indented heredoc with blank next line\n\n\tOne tab indented heredoc with blank previous line\n\tEOF", [(1, "heredoc"), (1, "One tab indented heredoc with blank next line\n\nOne tab indented heredoc with blank previous line")]),
        ("heredoc <<EOF\nThe next line is a blank line with one tab\n\t\nThe previous line is a blank line with one tab\nEOF", [(1, "heredoc"), (1, "The next line is a blank line with one tab\n\t\nThe previous line is a blank line with one tab")]),
    ];

    private static readonly (string Entrada, string Error)[] CasosConError =
    [
        ("not-a-heredoc <<\n", "missing opening heredoc marker on line #1; must contain only alphanumeric characters, dashes and underscores; got empty string"),
        ("heredoc <<<EOF\n\tcontent\n\tEOF same-line-arg\n\t", "too many '<' for heredoc on line #1; only use two, for example <<END"),
        ("heredoc <<EOF\n\tcontent\n\t", "incomplete heredoc <<EOF on line #3, expected ending marker EOF"),
        ("heredoc <<EOF\n\tcontent\n\t\tEOF\n\t", "mismatched leading whitespace in heredoc <<EOF on line #2 [\tcontent], expected whitespace [\t\t] to match the closing marker"),
        ("heredoc <<EOF\n        content\n\t\tEOF\n\t", "mismatched leading whitespace in heredoc <<EOF on line #2 [        content], expected whitespace [\t\t] to match the closing marker"),
        ("heredoc <<EOF\n\t\tThe next line is a blank line with one tab less than the correct indentation\n\t\n\t\tThe previous line is a blank line with one tab less than the correct indentation\n\t\tEOF", "mismatched leading whitespace in heredoc <<EOF on line #3 [\t], expected whitespace [\t\t] to match the closing marker"),
    ];

    public static TheoryData<int> IndicesDeCasos => [.. Enumerable.Range(0, Casos.Length)];

    public static TheoryData<int> IndicesDeCasosConError => [.. Enumerable.Range(0, CasosConError.Length)];

    [Theory]
    [MemberData(nameof(IndicesDeCasos))]
    public void Tokeniza_como_Caddy(int caso)
    {
        var (entrada, esperados) = Casos[caso];

        LexerCaddyfile.Tokenizar(entrada).Select(t => (t.Linea, t.Texto))
            .Should().Equal(esperados, "es el caso {0} de TestLexer en Caddy 2.11.4", caso);
    }

    [Theory]
    [MemberData(nameof(IndicesDeCasosConError))]
    public void Falla_como_Caddy(int caso)
    {
        var (entrada, error) = CasosConError[caso];

        var tokenizar = () => LexerCaddyfile.Tokenizar(entrada);

        tokenizar.Should().Throw<FormatException>().Which.Message.Should().Be(error);
    }

    /// <summary>
    /// TestLexer no mira <c>wasQuoted</c>, y de él depende <c>NumLineBreaks</c> y, con él,
    /// dónde acaba una directiva: tras un heredoc, <c>y</c> sigue en la línea de <c>x</c>.
    /// </summary>
    [Fact]
    public void Marca_el_tipo_de_comillas_de_cada_token()
    {
        var tokens = LexerCaddyfile.Tokenizar("a \"b\" `c` x <<FIN\n*\nFIN y");

        tokens.Select(t => (t.Texto, t.Comillas)).Should().Equal(
            ("a", '\0'), ("b", '"'), ("c", '`'), ("x", '\0'), ("*", '<'), ("y", '\0'));
        (tokens[4].Linea + tokens[4].SaltosDeLinea).Should().Be(tokens[5].Linea);
    }

    /// <summary>
    /// Caddy 2.11.7 (#7875): una llave entrecomillada es un argumento literal y no abre ni
    /// cierra bloque. Hasta 2.11.4 sí lo hacía; el compose de producción fija 2.11.9 (mismo comportamiento).
    /// </summary>
    [Fact]
    public void Una_llave_entrecomillada_es_un_argumento_y_no_un_bloque()
    {
        var bloques = ArbolCaddyfile.Leer(LexerCaddyfile.Tokenizar("a {\n\tb \"{\"\n\tc `}`\n}\n"));

        bloques.Should().ContainSingle();
        var segmentos = bloques[0].Cuerpo.Segmentos;
        segmentos.Select(s => string.Join(" ", s.Tokens.Select(t => t.Texto))).Should().Equal("b {", "c }");
        segmentos.Should().OnlyContain(s => s.Bloques.Count == 0);
    }

    /// <summary>
    /// <c>Tokenize</c> llama a <c>load</c>, que lee la primera runa para descartar la marca
    /// de orden de bytes: con la entrada vacía, <c>ReadRune</c> devuelve <c>io.EOF</c> y
    /// <c>Tokenize</c> lo devuelve como error. Una entrada con solo la marca no falla.
    /// </summary>
    [Fact]
    public void Una_entrada_vacia_falla_con_EOF_como_Caddy()
    {
        var tokenizar = () => LexerCaddyfile.Tokenizar("");

        tokenizar.Should().Throw<FormatException>().Which.Message.Should().Be("EOF");
        LexerCaddyfile.Tokenizar("﻿").Should().BeEmpty();
    }

    [Fact]
    public void Los_casos_son_los_cincuenta_de_TestLexer()
    {
        (Casos.Length + CasosConError.Length).Should().Be(50);
    }
}