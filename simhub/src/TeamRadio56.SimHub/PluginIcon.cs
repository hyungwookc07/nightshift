using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TeamRadio56.SimHub
{
    /// <summary>
    /// SimHub 좌측 메뉴 아이콘.
    ///
    /// .resx 리소스나 SimHub의 ToIcon 확장에 의존하지 않도록 PNG를 base64로
    /// 코드에 직접 넣는다 (빌드 실패 지점 최소화).
    /// tools/gen_icon.py 로 생성 — 직접 수정하지 말 것.
    /// </summary>
    public static class PluginIcon
    {
        private static ImageSource _cached;

        private const string Base64 =
            "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAYAAABzenr0AAAA2ElEQVR42u2XvQ3CMBBGXaSkZIQMwBAZgzJjpGOMDM" +
            "EAGSIDMAIDUKQwRjok88l/zX0nJFu65kWnPL9Ucd57ZzmuC/yDwOJ/zyZ8Av4MM4Q5hzng2Sg7D+DXFoEdlmbhK/BV" +
            "+Ax8F34B/gpzqr18hKVDbjjIjeMzyc4GfBF+A35v+QSq+VsEVPPXBNTz1wTU89cE1POXBCj5SwKU/CUBSv6cAC1/To" +
            "CWPydAy58SoOZPCVDzpwSo+VGAnh8F6PlRgJ4/FjDJHwuY5I8FTPJ/Bczy9z+jLvCZN2abhzQy+hyjAAAAAElFTkSu" +
            "QmCC";

        public static ImageSource Get()
        {
            if (_cached != null)
                return _cached;
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.StreamSource = new MemoryStream(Convert.FromBase64String(Base64));
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                _cached = image;
            }
            catch (Exception)
            {
                _cached = null;   // 아이콘 때문에 플러그인이 죽지 않게
            }
            return _cached;
        }
    }
}
