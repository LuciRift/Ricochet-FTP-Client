using Ricochet.Ftp.Core.Import;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Tests;

public sealed class FileZillaImporterTests
{
    private const string Xml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <FileZilla3 version="3.66.0" platform="windows">
          <Servers>
            <Server>
              <Host>ftp.example.com</Host>
              <Port>21</Port>
              <Protocol>0</Protocol>
              <Type>0</Type>
              <User>alice</User>
              <Pass encoding="base64">c2VjcmV0IHBhc3M=</Pass>
              <Logontype>1</Logontype>
              <PasvMode>MODE_DEFAULT</PasvMode>
              <Name>Main site</Name>
              <Comments>Production</Comments>
              <LocalDir>C:\Sites\main</LocalDir>
              <RemoteDir>1 0 4 home 5 alice 8 my files</RemoteDir>
              Main site
            </Server>
            <Folder expanded="1">Clients
              <Folder expanded="0">Acme
                <Server>
                  <Host>sftp.acme.test</Host>
                  <Port>2222</Port>
                  <Protocol>1</Protocol>
                  <User>deploy</User>
                  <Logontype>5</Logontype>
                  <Keyfile>C:\keys\acme.ppk</Keyfile>
                  Acme SFTP
                </Server>
              </Folder>
              <Server>
                <Host>secure.test</Host>
                <Port>990</Port>
                <Protocol>3</Protocol>
                <User>bob</User>
                <Pass encoding="crypt">AAAA</Pass>
                <Logontype>1</Logontype>
                <PasvMode>MODE_ACTIVE</PasvMode>
                Implicit box
              </Server>
            </Folder>
            <Server>
              <Host>public.test</Host>
              <Protocol>6</Protocol>
              <Logontype>0</Logontype>
              Mirror
            </Server>
            <Server>
              <Host>bucket.test</Host>
              <Protocol>5</Protocol>
              Some S3
            </Server>
          </Servers>
        </FileZilla3>
        """;

    private static readonly ImportResult Result = FileZillaImporter.Parse(Xml);

    private static ImportedSite Named(string name) => Result.Sites.Single(s => s.Site.Name == name);

    [Fact]
    public void ReadsEverySupportedServer()
    {
        Assert.Equal(4, Result.Sites.Count);
        Assert.Single(Result.Skipped);
        Assert.Contains("Some S3", Result.Skipped[0]);
    }

    [Fact]
    public void ReadsAPlainFtpSite()
    {
        var main = Named("Main site");

        Assert.Equal(Protocol.Ftp, main.Site.Protocol);
        Assert.Equal(FtpEncryption.Explicit, main.Site.Encryption);
        Assert.Equal("ftp.example.com", main.Site.Host);
        Assert.Equal(0, main.Site.Port);
        Assert.Equal("alice", main.Site.User);
        Assert.Equal("secret pass", main.Password);
        Assert.Equal("/home/alice/my files", main.Site.RemotePath);
        Assert.Equal(@"C:\Sites\main", main.Site.LocalPath);
        Assert.Equal("Production", main.Site.Notes);
        Assert.Null(main.Site.Group);
    }

    [Fact]
    public void KeepsNestedFoldersAsTheGroup()
    {
        var acme = Named("Acme SFTP");

        Assert.Equal("Clients / Acme", acme.Site.Group);
        Assert.Equal(Protocol.Sftp, acme.Site.Protocol);
        Assert.Equal(2222, acme.Site.Port);
        Assert.Equal(AuthKind.PrivateKey, acme.Site.Auth);
        Assert.Equal(@"C:\keys\acme.ppk", acme.Site.KeyPath);
    }

    [Fact]
    public void WarnsAboutMasterPasswordProtectedPasswords()
    {
        var box = Named("Implicit box");

        Assert.Equal(FtpEncryption.Implicit, box.Site.Encryption);
        Assert.False(box.Site.Passive);
        Assert.Null(box.Password);
        Assert.Contains("master password", box.Warning);
        Assert.Equal("Clients", box.Site.Group);
    }

    [Fact]
    public void ReadsAnonymousPlainFtp()
    {
        var mirror = Named("Mirror");

        Assert.Equal(FtpEncryption.None, mirror.Site.Encryption);
        Assert.Equal(AuthKind.Anonymous, mirror.Site.Auth);
    }

    [Theory]
    [InlineData("1 0 4 home 4 user", "/home/user")]
    [InlineData("1 0", "/")]
    [InlineData("1 0 7 my docs", "/my docs")]
    [InlineData("", null)]
    public void DecodesRemoteDirs(string value, string? expected) =>
        Assert.Equal(expected, FileZillaImporter.DecodeRemoteDir(value));
}
