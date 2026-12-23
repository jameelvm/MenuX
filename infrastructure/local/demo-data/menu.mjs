// The sample restaurant: 60 invented items in 8 sections, English and Arabic (week-7 decision Q5).
// Synthetic data only. The Arabic texts are drafts; allergens and tags are made up for display tests.
// Item: [English, Arabic, English description, Arabic description, price in cents or sizes, allergens, dietary tags, extras]
// Sizes are [English, Arabic, cents] and replace the single price.

export const business = {
  slug: 'demo-palm-court',
  displayName: 'Palm Court Kitchen (demo)',
  businessType: 'restaurant',
  countryCode: 'US',
  supportedLanguages: ['en-US', 'ar'],
};
export const location = { slug: 'riverside', name: 'Riverside', timezone: 'America/New_York' };
export const qrName = 'Front window';
export const menu = {
  name: ['All Day Menu', 'قائمة اليوم'],
  description: ['Served from opening until close.', 'تُقدَّم من الافتتاح حتى الإغلاق.'],
};

export const extras = {
  sauce: { name: ['Choose a sauce', 'اختر الصلصة'], min: 0, max: 2, options: [['Garlic', 'ثوم', 0], ['Tahini', 'طحينة', 50], ['Hot chili', 'فلفل حار', 50]] },
  side: { name: ['Choose a side', 'اختر طبقًا جانبيًا'], min: 1, max: 1, options: [['Fries', 'بطاطس مقلية', 0], ['Rice', 'أرز', 0], ['Green salad', 'سلطة خضراء', 150]] },
  milk: { name: ['Milk', 'الحليب'], min: 0, max: 1, options: [['Whole milk', 'حليب كامل الدسم', 0], ['Oat milk', 'حليب الشوفان', 75]] },
};

const cup = (s, l) => [['Small', 'صغير', s], ['Large', 'كبير', l]];
const plate = (r, l) => [['Regular', 'عادي', r], ['Sharing', 'للمشاركة', l]];
const V = ['vegetarian'];
const VG = ['vegan', 'vegetarian'];

export const sections = [
  { name: ['Starters', 'المقبلات'], items: [
    ['Classic Hummus', 'حمص كلاسيكي', 'Chickpeas, tahini, lemon and olive oil.', 'حمص مع الطحينة والليمون وزيت الزيتون.', plate(750, 1250), ['sesame'], VG],
    ['Smoky Eggplant Dip', 'متبل الباذنجان', 'Fire-roasted eggplant with tahini and garlic.', 'باذنجان مشوي على النار مع الطحينة والثوم.', 800, ['sesame'], VG],
    ['Crispy Falafel', 'فلافل مقرمشة', 'Six herb falafel with pickles.', 'ست حبات فلافل بالأعشاب مع المخلل.', 850, ['sesame'], VG, ['sauce']],
    ['Halloumi Fries', 'أصابع الحلوم', 'Golden halloumi with honey and thyme.', 'حلوم ذهبي مع العسل والزعتر.', 1050, ['milk', 'wheat'], V],
    ['Stuffed Vine Leaves', 'ورق عنب محشي', 'Rice, tomato and fresh mint, served cold.', 'أرز وطماطم ونعناع طازج، يُقدَّم باردًا.', 900, [], VG],
    ['Cheese Rolls', 'رقائق الجبن', 'Crisp pastry with white cheese and parsley.', 'عجين مقرمش محشو بالجبن الأبيض والبقدونس.', 875, ['milk', 'wheat', 'egg'], V],
    ['Garlic Shrimp', 'روبيان بالثوم', 'Pan-seared shrimp, garlic butter and lemon.', 'روبيان مقلي مع زبدة الثوم والليمون.', 1450, ['crustacean_shellfish', 'milk'], []],
    ['Spiced Potatoes', 'بطاطس حارة', 'Crisp potatoes, coriander and chili.', 'بطاطس مقرمشة مع الكزبرة والفلفل الحار.', 700, [], VG],
  ] },
  { name: ['Soups & Salads', 'الشوربات والسلطات'], items: [
    ['Red Lentil Soup', 'شوربة العدس', 'Slow-cooked lentils, cumin and lemon.', 'عدس مطبوخ ببطء مع الكمون والليمون.', cup(550, 850), [], VG],
    ['Roast Tomato Soup', 'شوربة الطماطم المشوية', 'Oven-roasted tomatoes and basil.', 'طماطم مشوية في الفرن مع الريحان.', cup(550, 850), ['milk'], V],
    ['Fattoush', 'فتوش', 'Garden vegetables, sumac and toasted bread.', 'خضار طازجة مع السماق والخبز المحمص.', plate(950, 1500), ['wheat'], VG],
    ['Tabbouleh', 'تبولة', 'Parsley, bulgur, tomato and lemon.', 'بقدونس وبرغل وطماطم وليمون.', 900, ['wheat'], VG],
    ['Grilled Chicken Salad', 'سلطة الدجاج المشوي', 'Charred chicken, greens and yogurt dressing.', 'دجاج مشوي مع الخضار وصلصة اللبن.', 1450, ['milk'], []],
    ['Beet & Goat Cheese Salad', 'سلطة الشمندر وجبن الماعز', 'Roast beets, goat cheese and walnuts.', 'شمندر مشوي مع جبن الماعز والجوز.', 1250, ['milk', 'tree_nuts'], V],
    ['Quinoa Citrus Bowl', 'طبق الكينوا والحمضيات', 'Quinoa, orange, avocado and mint.', 'كينوا وبرتقال وأفوكادو ونعناع.', 1300, [], VG],
  ] },
  { name: ['From the Grill', 'من المشواة'], items: [
    ['Chicken Skewers', 'شيش طاووق', 'Lemon and garlic marinated chicken.', 'دجاج متبل بالليمون والثوم.', 1750, ['milk'], [], ['side', 'sauce']],
    ['Lamb Kofta', 'كفتة لحم الغنم', 'Minced lamb, parsley and warm spices.', 'لحم غنم مفروم مع البقدونس والبهارات.', 1950, [], [], ['side']],
    ['Beef Tenderloin', 'فيليه لحم البقر', 'Grilled tenderloin with pepper sauce.', 'فيليه مشوي مع صلصة الفلفل.', [['6 oz', '170 غ', 2900], ['10 oz', '280 غ', 3900]], ['milk'], [], ['side']],
    ['Mixed Grill', 'مشاوي مشكلة', 'Chicken, kofta and lamb chops.', 'دجاج وكفتة وريش غنم.', plate(2600, 4800), ['milk'], [], ['side']],
    ['Lamb Chops', 'ريش غنم', 'Four chops with rosemary and garlic.', 'أربع قطع مع إكليل الجبل والثوم.', 2800, [], [], ['side']],
    ['Grilled Sea Bass', 'سمك القاروص المشوي', 'Whole fish, lemon and herb oil.', 'سمكة كاملة مع الليمون وزيت الأعشاب.', 2700, ['fish'], []],
    ['Charred Cauliflower', 'قرنبيط مشوي', 'Whole cauliflower, tahini and pomegranate.', 'قرنبيط كامل مع الطحينة والرمان.', 1500, ['sesame'], VG],
    ['Portobello Skewers', 'أسياخ الفطر', 'Mushroom, pepper and onion.', 'فطر وفلفل وبصل.', 1450, [], VG],
  ] },
  { name: ['Main Dishes', 'الأطباق الرئيسية'], items: [
    ['Chicken Biryani', 'برياني الدجاج', 'Fragrant rice, saffron and crisp onions.', 'أرز عطري مع الزعفران والبصل المقرمش.', 1850, ['milk'], []],
    ['Slow-Cooked Lamb Shank', 'موزة غنم مطهوة ببطء', 'Tender lamb over spiced rice.', 'لحم غنم طري فوق أرز متبل.', 2500, ['tree_nuts'], []],
    ['Vegetable Tagine', 'طاجن الخضار', 'Root vegetables, apricot and chickpeas.', 'خضار جذرية مع المشمش والحمص.', 1650, [], VG],
    ['Baked Salmon', 'سلمون بالفرن', 'Salmon, dill and roast potatoes.', 'سلمون مع الشبت والبطاطس المشوية.', 2400, ['fish', 'milk'], []],
    ['Moussaka', 'مسقعة', 'Layers of eggplant, tomato and chickpeas.', 'طبقات من الباذنجان والطماطم والحمص.', 1600, [], VG],
    ['Shrimp Linguine', 'لينغويني بالروبيان', 'Shrimp, chili, garlic and olive oil.', 'روبيان مع الفلفل الحار والثوم وزيت الزيتون.', 2150, ['crustacean_shellfish', 'wheat'], []],
    ['Mushroom Risotto', 'ريزوتو الفطر', 'Creamy rice, wild mushrooms and parmesan.', 'أرز كريمي مع الفطر البري وجبن البارميزان.', 1800, ['milk'], V],
    ['Stuffed Peppers', 'فلفل محشي', 'Peppers filled with rice, herbs and tomato.', 'فلفل محشو بالأرز والأعشاب والطماطم.', 1550, [], VG],
  ] },
  { name: ['Wraps & Burgers', 'اللفائف والبرغر'], items: [
    ['Chicken Shawarma Wrap', 'لفافة شاورما الدجاج', 'Roast chicken, garlic sauce and pickles.', 'دجاج مشوي مع صلصة الثوم والمخلل.', 1250, ['wheat', 'egg'], [], ['sauce']],
    ['Falafel Wrap', 'لفافة الفلافل', 'Falafel, tahini and crunchy salad.', 'فلافل مع الطحينة والسلطة المقرمشة.', 1100, ['wheat', 'sesame'], VG, ['sauce']],
    ['Palm Court Burger', 'برغر بالم كورت', 'Beef patty, cheddar and house sauce.', 'قرص لحم بقري مع جبن الشيدر وصلصة البيت.', [['Single', 'قطعة واحدة', 1500], ['Double', 'قطعتان', 1950]], ['wheat', 'milk', 'egg', 'sesame'], [], ['side']],
    ['Crispy Chicken Burger', 'برغر الدجاج المقرمش', 'Buttermilk chicken and slaw.', 'دجاج مقرمش مع سلطة الملفوف.', 1450, ['wheat', 'milk', 'egg'], []],
    ['Halloumi Burger', 'برغر الحلوم', 'Grilled halloumi, tomato and basil.', 'حلوم مشوي مع الطماطم والريحان.', 1400, ['wheat', 'milk'], V],
    ['Black Bean Burger', 'برغر الفاصوليا السوداء', 'Bean patty, avocado and lime.', 'قرص فاصوليا مع الأفوكادو والليمون.', 1350, ['wheat', 'soy'], VG],
    ['Steak Sandwich', 'ساندويتش ستيك', 'Sliced steak, onions and mustard.', 'شرائح ستيك مع البصل والخردل.', 1700, ['wheat'], []],
  ] },
  { name: ['Sides', 'الأطباق الجانبية'], items: [
    ['Fries', 'بطاطس مقلية', 'Sea salt and paprika.', 'ملح البحر والبابريكا.', cup(450, 650), [], VG],
    ['Saffron Rice', 'أرز بالزعفران', 'Steamed basmati rice.', 'أرز بسمتي مطهو على البخار.', 450, [], VG],
    ['Warm Flatbread', 'خبز ساخن', 'Baked to order.', 'يُخبز عند الطلب.', 300, ['wheat'], VG],
    ['Grilled Vegetables', 'خضار مشوية', 'Zucchini, peppers and red onion.', 'كوسا وفلفل وبصل أحمر.', 700, [], VG],
    ['Mixed Pickles', 'مخللات مشكلة', 'Turnip, cucumber and chili.', 'لفت وخيار وفلفل.', 350, [], VG],
    ['Cucumber Yogurt', 'خيار باللبن', 'Cool yogurt, cucumber and mint.', 'لبن بارد مع الخيار والنعناع.', 450, ['milk'], V],
  ] },
  { name: ['Desserts', 'الحلويات'], items: [
    ['Pistachio Baklava', 'بقلاوة بالفستق', 'Crisp layers, pistachio and light syrup.', 'طبقات مقرمشة مع الفستق والقطر الخفيف.', [['3 pieces', '3 قطع', 700], ['6 pieces', '6 قطع', 1250]], ['tree_nuts', 'wheat', 'milk'], V],
    ['Warm Cheese Kunafa', 'كنافة بالجبن', 'Shredded pastry, soft cheese and syrup.', 'عجينة الكنافة مع الجبن الطري والقطر.', 950, ['milk', 'wheat', 'tree_nuts'], V],
    ['Rose Milk Pudding', 'مهلبية بماء الورد', 'Chilled milk pudding with rose water.', 'مهلبية باردة بماء الورد.', 650, ['milk'], V],
    ['Chocolate Fondant', 'فوندان الشوكولاتة', 'Molten center, vanilla ice cream.', 'قلب ذائب مع آيس كريم الفانيليا.', 900, ['milk', 'egg', 'wheat'], V],
    ['Date Cake', 'كعكة التمر', 'Sticky date cake with toffee sauce.', 'كعكة تمر طرية مع صلصة التوفي.', 850, ['milk', 'egg', 'wheat'], V],
    ['Fresh Fruit Plate', 'طبق فواكه طازجة', 'Seasonal fruit, cut to order.', 'فواكه موسمية تُقطع عند الطلب.', plate(800, 1400), [], VG],
    ['House Ice Cream', 'آيس كريم البيت', 'Vanilla, pistachio or chocolate.', 'فانيليا أو فستق أو شوكولاتة.', [['One scoop', 'كرة واحدة', 400], ['Three scoops', 'ثلاث كرات', 950]], ['milk', 'tree_nuts'], V],
  ] },
  { name: ['Drinks', 'المشروبات'], items: [
    ['Fresh Orange Juice', 'عصير برتقال طازج', 'Squeezed to order.', 'يُعصر عند الطلب.', cup(500, 750), [], VG],
    ['Mint Lemonade', 'ليمون بالنعناع', 'Lemon, fresh mint and crushed ice.', 'ليمون ونعناع طازج وثلج مجروش.', cup(475, 725), [], VG],
    ['Cardamom Coffee', 'قهوة بالهيل', 'Traditional pot, lightly spiced.', 'دلة تقليدية بنكهة خفيفة.', 450, [], VG],
    ['Cafe Latte', 'كافيه لاتيه', 'Espresso with steamed milk.', 'إسبريسو مع حليب مبخر.', cup(450, 575), ['milk'], V, ['milk']],
    ['Mint Tea', 'شاي بالنعناع', 'Green tea and fresh mint.', 'شاي أخضر مع النعناع الطازج.', 375, [], VG],
    ['Mango Smoothie', 'سموذي المانجو', 'Mango, yogurt and honey.', 'مانجو ولبن وعسل.', cup(600, 850), ['milk'], V],
    ['Iced Hibiscus', 'كركديه مثلج', 'Chilled hibiscus with orange peel.', 'كركديه بارد مع قشر البرتقال.', 450, [], VG],
    ['Sparkling Water', 'مياه غازية', 'Glass bottle, 330 ml.', 'زجاجة 330 مل.', 325, [], VG],
    ['Still Water', 'مياه معدنية', 'Glass bottle, 330 ml.', 'زجاجة 330 مل.', 275, [], VG],
  ] },
];

/** Shown as sold out, so that state can be seen too. */
export const soldOut = 'Lamb Chops';
