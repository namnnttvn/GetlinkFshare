namespace GetlinkFshare.Exceptions
{
    public class PasswordIncorrectException : Exception
    {
        public PasswordIncorrectException() : base("Mật khẩu file không đúng hoặc không được để trống.") { }
    }
}
