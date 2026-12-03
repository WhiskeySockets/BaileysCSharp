using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BaileysCSharp.Core.Events.Stores
{

    public interface IUpdateable<T>
    {
        public event EventHandler<T> Update;
    }
}
