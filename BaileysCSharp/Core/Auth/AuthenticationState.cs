using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BaileysCSharp.Core.Auth
{
    public class AuthenticationState
    {
        public AuthenticationCreds Creds { get; set; }
        public ISignalKeyStore Keys { get; set; }
    }
}
