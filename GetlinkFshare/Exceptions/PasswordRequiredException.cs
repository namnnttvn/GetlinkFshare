namespace GetlinkFshare.Exceptions
{
    public class PasswordRequiredException  : Exception
    {
        public PasswordRequiredException() : base("File được bảo vệ bằng mật khẩu. Vui lòng cung cấp mật khẩu.") { }
    }
}
