namespace PackagePlugin.Greetings
{
    public static class Greeting
    {
        public static string For(string firstName, string lastName) =>
            "Welcome " + ((firstName + " " + lastName).Trim().Length == 0 ? "new contact" : (firstName + " " + lastName).Trim());
    }
}
